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
            "ALTER TABLE sales.command_receipts DROP CONSTRAINT ck_command_receipt_format",
            Token
        );
        await ApiLogins.VerifyAsync(
            proof.AccessConnection,
            proof.SalesConnection,
            proof.InventoryConnection,
            Token
        );

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using var restarted = await proof.RestartAsync(postgres);
        });
        Assert.Contains("sales.command_receipts", failure.Message, StringComparison.Ordinal);
    }

    // Each fault gives Access one right that nothing else in the check refuses.
    [Theory]
    [InlineData("GRANT DELETE ON access.users TO")]
    [InlineData("GRANT USAGE ON SCHEMA inventory TO")]
    [InlineData("GRANT CREATE ON SCHEMA access TO")]
    public async Task AccessLogin_WithARightBeyondItsDeclaration_IsRefused(string fault)
    {
        await using var proof = await StartRowSecurityAsync();
        using var identifiers = new NpgsqlCommandBuilder();
        await Sql.ExecuteAsync(
            proof.OwnerConnection,
            $"{fault} {identifiers.QuoteIdentifier(proof.AccessRole)}",
            Token
        );

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ApiLogins.VerifyAsync(
                proof.AccessConnection,
                proof.SalesConnection,
                proof.InventoryConnection,
                Token
            )
        );
        Assert.Contains(proof.AccessRole, failure.Message, StringComparison.Ordinal);
    }
}
