using Gloaming.Tests.Infrastructure;
using Npgsql;

namespace Gloaming.Samples.Wholesale.Tests.Api;

// Composes: the Api's one restricted login per module.
// Protects: the schema boundary between those logins and the Inventory login's check at start.
public sealed partial class RowSecurityTests
{
    [Fact]
    public async Task ModuleLogins_OnAStatementOutsideTheirGrants_AreRefusedByTheDatabase()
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
    public async Task InventoryLogin_WithMoreOrLessThanItsGrants_IsRefusedAtStart(string fault)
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
}
