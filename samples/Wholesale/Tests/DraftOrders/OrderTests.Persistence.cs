using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Samples.Wholesale.Tests.DraftOrders;

// Composes: Tenancy, Persistence RLS and the EntityFrameworkCore save coordinator.
// Protects: draft-order root concurrency and tenant keys.
public sealed partial class OrderTests
{
    [Fact]
    public async Task LineEdits_ToDifferentLinesAtOneVersion_ConflictAfterTheFirstCommit()
    {
        var logins = await SeedAsync();
        await using var provider = SalesComposition.CreateProvider(logins);
        await using var first = SalesComposition.CreateScope(provider);
        await using var second = SalesComposition.CreateScope(provider);
        var firstDb = first.ServiceProvider.GetRequiredService<SalesDbContext>();
        var secondDb = second.ServiceProvider.GetRequiredService<SalesDbContext>();
        await using var firstTx = await firstDb.Database.BeginTransactionAsync(Token);
        await using var secondTx = await secondDb.Database.BeginTransactionAsync(Token);
        Assert.Equal(
            90,
            Assert
                .IsType<DraftOrderChangeResult.Changed>(
                    await ChangeAsync(first, 1, [new DraftOrderLineChange.Change(First, 7, 10)])
                )
                .Proposed.Total
        );
        Assert.Equal(
            80,
            Assert
                .IsType<DraftOrderChangeResult.Changed>(
                    await ChangeAsync(second, 1, [new DraftOrderLineChange.Change(Second, 3, 20)])
                )
                .Proposed.Total
        );
        await firstDb.SaveChangesAsync(Token);
        await firstTx.CommitAsync(Token);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
            secondDb.SaveChangesAsync(Token)
        );
        await secondTx.RollbackAsync(CancellationToken.None);
        await AssertOrderAsync(
            provider,
            2,
            90,
            new(First, "DEMO-NOTEBOOK", 7, 10),
            new(Second, "DEMO-NOTEBOOK", 1, 20)
        );
        await using var stale = SalesComposition.CreateScope(provider);
        var database = stale.ServiceProvider.GetRequiredService<SalesDbContext>();
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        Assert.IsType<DraftOrderChangeResult.Conflict>(
            await ChangeAsync(stale, 1, [new DraftOrderLineChange.Change(Second, 3, 20)])
        );
        Assert.False(database.ChangeTracker.HasChanges());
    }

    [Theory]
    [InlineData("root")]
    [InlineData("child")]
    [InlineData("commit")]
    public async Task LineBatch_WhenItsSaveOrCommitFails_ChangesNoRowAndCanBeRetried(string fault)
    {
        var logins = await SeedAsync();
        await using var provider = SalesComposition.CreateProvider(logins);
        string sql = fault switch
        {
            "root" =>
                "ALTER TABLE sales.draft_orders ADD CONSTRAINT injected_fault CHECK (version <= 1)",
            "child" =>
                "ALTER TABLE sales.draft_order_lines ADD CONSTRAINT injected_fault CHECK (quantity <> 3)",
            "commit" => """
                CREATE FUNCTION sales.injected_fault() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN RAISE EXCEPTION 'draft commit rejected' USING ERRCODE = 'WS001'; END; $$;
                CREATE CONSTRAINT TRIGGER injected_fault AFTER UPDATE ON sales.draft_orders
                DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION sales.injected_fault();
                """,
            _ => throw new InvalidOperationException(),
        };
        await Sql.ExecuteAsync(logins.Owner, sql, Token);
        Guid added = Guid.NewGuid();
        DraftOrderLineChange[] changes =
        [
            new DraftOrderLineChange.Change(First, 3, 10),
            new DraftOrderLineChange.Remove(Second),
            new DraftOrderLineChange.Add(new(added, "DEMO-NOTEBOOK", 1, 5)),
        ];
        await using (var write = SalesComposition.CreateScope(provider))
        {
            var database = write.ServiceProvider.GetRequiredService<SalesDbContext>();
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.IsType<DraftOrderChangeResult.Changed>(await ChangeAsync(write, 1, changes));
            if (fault == "commit")
            {
                await database.SaveChangesAsync(Token);
                await AssertOriginalAsync(provider);
                var failure = await Assert.ThrowsAsync<PostgresException>(() =>
                    transaction.CommitAsync(Token)
                );
                Assert.Equal("WS001", failure.SqlState);
            }
            else
            {
                await Assert.ThrowsAsync<DbUpdateException>(() => database.SaveChangesAsync(Token));
            }

            // PostgreSQL already rolled back a rejected deferred-constraint COMMIT.
            if (fault != "commit")
                await transaction.RollbackAsync(CancellationToken.None);
        }

        await AssertOriginalAsync(provider);
        await Sql.ExecuteAsync(
            logins.Owner,
            fault == "commit"
                ? "DROP TRIGGER injected_fault ON sales.draft_orders; DROP FUNCTION sales.injected_fault()"
                : $"ALTER TABLE sales.{(fault == "root" ? "draft_orders" : "draft_order_lines")} DROP CONSTRAINT injected_fault",
            Token
        );
        await using var recovered = SalesComposition.CreateScope(provider);
        var recoveredDb = recovered.ServiceProvider.GetRequiredService<SalesDbContext>();
        await using var recoveredTx = await recoveredDb.Database.BeginTransactionAsync(Token);
        Assert.IsType<DraftOrderChangeResult.Changed>(await ChangeAsync(recovered, 1, changes));
        await recoveredDb.SaveChangesAsync(Token);
        await recoveredTx.CommitAsync(Token);
        await AssertOrderAsync(
            provider,
            2,
            35,
            new(First, "DEMO-NOTEBOOK", 3, 10),
            new(added, "DEMO-NOTEBOOK", 1, 5)
        );
    }

    [Theory]
    [InlineData("child")]
    [InlineData("customer")]
    public async Task CrossOrganizationReference_InsertedByTheTableOwner_ViolatesTheForeignKey(
        string reference
    )
    {
        var logins = await SeedAsync();
        string sql =
            reference == "child"
                ? $"INSERT INTO sales.draft_order_lines (organization_key, order_id, id, sku, quantity, unit_price) VALUES ('wholesale-beta', '{Id:D}', '{Guid.NewGuid():D}', 'DEMO-NOTEBOOK', 1, 1)"
                : $"INSERT INTO sales.draft_orders (organization_key, id, customer_id, code, version, currency, total_limit, is_submitted) VALUES ('wholesale-beta', '{Guid.NewGuid():D}', '{SalesDemoSeed.AlphaCustomerId:D}', 'CROSS-TENANT', 1, 'EUR', 100, false)";
        var failure = await Assert.ThrowsAsync<PostgresException>(() =>
            Sql.ExecuteAsync(logins.Owner, sql, Token)
        );
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, failure.SqlState);
        await using var provider = SalesComposition.CreateProvider(logins);
        await AssertOriginalAsync(provider);
        await using var beta = SalesComposition.CreateScope(provider, "wholesale-beta");
        Assert.Null(
            await beta.ServiceProvider.GetRequiredService<IDraftOrderQueries>().ReadAsync(Id, Token)
        );
    }
}
