using System.Data.Common;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Gloaming.Samples.Wholesale.Sales.OrderAllowances;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Reactions;

// Composes: EventReactions with the EntityFrameworkCore save coordinator, Tenancy and
// Persistence RLS.
// Protects: allowance concurrency and failure classification.
public sealed partial class ReactionTests
{
    [Fact]
    public async Task ConcurrentSubmissions_SharingOneAllowance_CommitOnlyTheFirst()
    {
        var logins = await SetupAsync(firstAmount: 60, secondAmount: 60);
        await using var provider = SalesComposition.CreateProvider(logins);
        await using var first = SalesComposition.CreateScope(provider);
        await using var second = SalesComposition.CreateScope(provider);
        await using var firstTx = await Db(first).Database.BeginTransactionAsync(Token);
        await using var secondTx = await Db(second).Database.BeginTransactionAsync(Token);
        Assert.IsType<DraftOrderChangeResult.Changed>(
            await Commands(first).SubmitAsync(new(First, 1), Token)
        );
        Assert.IsType<DraftOrderChangeResult.Changed>(
            await Commands(second).SubmitAsync(new(Second, 1), Token)
        );
        await Db(first).OrderAllowances.SingleAsync(Token);
        await Db(second).OrderAllowances.SingleAsync(Token);
        await Db(first).SaveChangesAsync(Token);
        await firstTx.CommitAsync(Token);
        var failure = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
            Db(second).SaveChangesAsync(Token)
        );
        Assert.IsType<OrderAllowanceRow>(Assert.Single(failure.Entries).Entity);
        Assert.Equal(0, Events(second).PendingCount);
        await secondTx.RollbackAsync(CancellationToken.None);
        await AssertStateAsync(logins, First, true, 60, 2);
        await AssertStateAsync(logins, Second, false, 60, 2);
    }

    [Theory]
    [InlineData("producer")]
    [InlineData("reaction")]
    [InlineData("commit")]
    public async Task Submission_WhenAWriteOrTheCommitFails_ChangesNeitherDraftNorAllowance(
        string fault
    )
    {
        var logins = await SetupAsync();
        string sql = fault switch
        {
            "producer" =>
                "ALTER TABLE sales.draft_orders ADD CONSTRAINT injected_fault CHECK (NOT is_submitted)",
            "reaction" =>
                "ALTER TABLE sales.customer_order_allowances ADD CONSTRAINT injected_fault CHECK (reserved = 0)",
            "commit" => """
                CREATE FUNCTION sales.injected_fault() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN RAISE EXCEPTION 'submission commit rejected' USING ERRCODE = 'WS001'; END; $$;
                CREATE CONSTRAINT TRIGGER injected_fault AFTER UPDATE ON sales.customer_order_allowances
                DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION sales.injected_fault();
                """,
            _ => throw new InvalidOperationException(),
        };
        await Sql.ExecuteAsync(logins.Owner, sql, Token);
        await using var provider = SalesComposition.CreateProvider(logins);
        await using (var scope = SalesComposition.CreateScope(provider))
        {
            var database = Db(scope);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.IsType<DraftOrderChangeResult.Changed>(
                await Commands(scope).SubmitAsync(new(First, 1), Token)
            );
            if (fault == "commit")
            {
                await database.SaveChangesAsync(Token);
                Assert.Equal(0, Events(scope).PendingCount);
                await AssertStateAsync(logins, First, false, 0, 1);
                var failure = await Assert.ThrowsAsync<PostgresException>(() =>
                    transaction.CommitAsync(Token)
                );
                Assert.Equal("WS001", failure.SqlState);
            }
            else
            {
                await Assert.ThrowsAsync<DbUpdateException>(() => database.SaveChangesAsync(Token));
                Assert.Equal(0, Events(scope).PendingCount);
                await transaction.RollbackAsync(CancellationToken.None);
            }
        }

        await AssertStateAsync(logins, First, false, 0, 1);
        await Sql.ExecuteAsync(
            logins.Owner,
            fault == "commit"
                ? "DROP TRIGGER injected_fault ON sales.customer_order_allowances; DROP FUNCTION sales.injected_fault()"
                : $"ALTER TABLE sales.{(fault == "producer" ? "draft_orders" : "customer_order_allowances")} DROP CONSTRAINT injected_fault",
            Token
        );
        await SubmitAndCommitAsync(provider, First);
        await AssertStateAsync(logins, First, true, 40, 2);
    }

    [Fact]
    public async Task RowForAnotherOrganization_AddedDuringTheReaction_IsRejectedOnSave()
    {
        var logins = await SetupAsync();
        var probe = new DuringAllowanceRead(database =>
            database.Add(
                new AddressRow
                {
                    Id = Guid.NewGuid(),
                    CustomerId = SalesDemoSeed.AlphaCustomerId,
                    OrganizationKey = "wholesale-beta",
                    AddressLine = "invalid handler work",
                }
            )
        );
        await using var provider = SalesComposition.CreateProvider(logins, probe);
        await using var scope = SalesComposition.CreateScope(provider);
        var database = Db(scope);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        Assert.IsType<DraftOrderChangeResult.Changed>(
            await Commands(scope).SubmitAsync(new(First, 1), Token)
        );
        await Assert.ThrowsAsync<Gloaming.Persistence.EntityFrameworkCore.TenantOwnershipException>(
            () =>
                database.SaveChangesAsync(Token)
        );
        Assert.True(probe.Invoked);
        await transaction.RollbackAsync(CancellationToken.None);
        await AssertStateAsync(logins, First, false, 0, 1);
    }

    // Inject faults at the actual required-handler read, before tracked-save validation.
    private sealed class DuringAllowanceRead(Action<SalesDbContext> action) : DbCommandInterceptor
    {
        public bool Invoked { get; private set; }

        private void Invoke(DbCommand command, CommandEventData eventData)
        {
            if (
                !Invoked
                && command.CommandText.Contains(
                    "customer_order_allowances",
                    StringComparison.Ordinal
                )
            )
            {
                Invoked = true;
                action((SalesDbContext)eventData.Context!);
            }
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result
        )
        {
            Invoke(command, eventData);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Invoke(command, eventData);
            return ValueTask.FromResult(result);
        }
    }
}
