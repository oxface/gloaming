using Gloaming.Samples.Wholesale.Api;
using Gloaming.Tests.Infrastructure;
using Npgsql;

namespace Gloaming.Samples.Wholesale.Tests.Api;

// Composes: the Api's one restricted login per module, and the storage verification of the receipts.
// Protects: the schema boundary between those logins, and what the Api checks at start.
public sealed partial class RowSecurityTests
{
    [Fact]
    public async Task StatementOutsideTheGrants_OnTheAccessOrInventoryLogin_IsDeniedByTheDatabase()
    {
        await using var proof = await StartRowSecurityAsync();
        foreach (
            var (login, statement) in new[]
            {
                (proof.AccessConnection, "SELECT count(*) FROM inventory.stock_availability"),
                (proof.InventoryConnection, "SELECT count(*) FROM access.memberships"),
                (
                    proof.InventoryConnection,
                    "UPDATE inventory.stock_availability SET available_quantity = 0"
                ),
                (proof.InventoryConnection, "DELETE FROM inventory.stock_availability"),
                (
                    proof.InventoryConnection,
                    "INSERT INTO inventory.stock_availability DEFAULT VALUES"
                ),
            }
        )
        {
            var denied = await Assert.ThrowsAsync<PostgresException>(() =>
                Sql.ExecuteAsync(login, statement, Token)
            );
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
        }
    }

    [Theory]
    [InlineData("GRANT SELECT ON access.memberships TO")]
    [InlineData("GRANT UPDATE ON inventory.stock_availability TO")]
    [InlineData("REVOKE SELECT ON inventory.stock_availability FROM")]
    public async Task InventoryLogin_WithMoreOrLessThanItsGrants_IsRefusedOnStartup(string fault)
    {
        await using var proof = await StartRowSecurityAsync();
        using var identifiers = new NpgsqlCommandBuilder();
        await Sql.ExecuteAsync(
            proof.OwnerConnection,
            $"{fault} {identifiers.QuoteIdentifier(proof.InventoryRole)}",
            Token
        );

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using var restarted = await proof.RestartAsync(postgres);
        });
        Assert.Contains(proof.InventoryRole, failure.Message, StringComparison.Ordinal);
    }

    // The policies and every grant are as they should be, so only the comparison of the table refuses.
    [Fact]
    public async Task ReceiptTable_WithoutItsFormatCheck_IsRefusedOnStartup()
    {
        await using var proof = await StartRowSecurityAsync();
        await Sql.ExecuteAsync(
            proof.OwnerConnection,
            "ALTER TABLE sales.command_receipts DROP CONSTRAINT command_receipts_format_version_check",
            Token
        );
        await proof.VerifyLoginsAsync();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using var restarted = await proof.RestartAsync(postgres);
        });
        Assert.Contains("sales.command_receipts", failure.Message, StringComparison.Ordinal);
    }

    // Only the check of the declared rights refuses these; a table-wide right is refused for the
    // table and for its columns. One application takes them in turn. After each one is revoked the
    // check passes again, so the next right is the only one too many.
    [Fact]
    public async Task AccessLogin_WithARightBeyondItsDeclaration_IsRefused()
    {
        await using var proof = await StartRowSecurityAsync();
        using var identifiers = new NpgsqlCommandBuilder();
        string role = identifiers.QuoteIdentifier(proof.AccessRole);
        var undetected = new List<string>();
        foreach (
            string right in new[]
            {
                "UPDATE ON access.audit_entries",
                "UPDATE (details) ON access.audit_entries",
                "DELETE ON access.audit_entries",
                "TRUNCATE ON access.audit_entries",
                "SELECT ON access.\"__EFMigrationsHistory\"",
                "SELECT (\"MigrationId\") ON access.\"__EFMigrationsHistory\"",
                "INSERT ON access.\"__EFMigrationsHistory\"",
                "UPDATE ON access.\"__EFMigrationsHistory\"",
                "DELETE ON access.\"__EFMigrationsHistory\"",
                "MAINTAIN ON access.\"__EFMigrationsHistory\"",
                "SELECT ON sales.customer_profiles",
                "SELECT ON inventory.stock_availability",
                "DELETE ON access.users",
                "USAGE ON SCHEMA inventory",
                "CREATE ON SCHEMA access",
            }
        )
        {
            await Sql.ExecuteAsync(proof.OwnerConnection, $"GRANT {right} TO {role}", Token);
            var failure = await Record.ExceptionAsync(proof.VerifyLoginsAsync);
            if (
                failure is not InvalidOperationException
                || !failure.Message.Contains(proof.AccessRole, StringComparison.Ordinal)
            )
                undetected.Add($"{right}: {failure?.GetType().Name ?? "accepted"}");

            await Sql.ExecuteAsync(proof.OwnerConnection, $"REVOKE {right} FROM {role}", Token);
            await proof.VerifyLoginsAsync();
        }

        Assert.True(undetected.Count == 0, string.Join(Environment.NewLine, undetected));
    }
}
