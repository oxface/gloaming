using Gloaming.EventSourcing.EventStoreBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.SqlServer.IntegrationTests;

// The package README's mapping for a consumer's UPDATE triggers: SQL Server refuses the OUTPUT
// clause of EF's update beside one, unless the model declares the trigger.
public sealed class SqlServerTriggerTests(SqlServerFixture sqlServer)
{
    [Fact]
    public async Task Append_ToTablesWithUpdateTriggersThatTheModelDeclares_IsSaved()
    {
        var provider = new SqlServerDatabase(sqlServer);
        var (connection, id) = await SeedAsync(provider);
        await ExecuteAsync(
            provider,
            connection,
            "CREATE TABLE ledger.audit_log (source varchar(20) NOT NULL);",
            """
            CREATE TRIGGER ledger.audit_streams ON ledger.event_streams AFTER UPDATE AS
            BEGIN
                SET NOCOUNT ON;
                INSERT ledger.audit_log SELECT 'streams' FROM inserted;
            END
            """,
            """
            CREATE TRIGGER ledger.audit_balances ON ledger.balances AFTER UPDATE AS
            BEGIN
                SET NOCOUNT ON;
                INSERT ledger.audit_log SELECT 'balances' FROM inserted;
            END
            """
        );
        var options = new DbContextOptionsBuilder<LedgerDatabase>().UseLedger(provider, connection);

        await using (var database = new TriggeredLedgerDatabase(options.Options))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var store = new LedgerStore(database);
            var ledger = (await store.GetForWritingAsync(id, cancellationToken: Token))!;
            ledger.Move(1);
            await store.AppendAsync(ledger, Token);
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await AssertCommittedAsync(provider, connection, id, 16, 3);
        await using var check = Open(provider, connection);
        var fired = await check
            .Database.SqlQueryRaw<string>(
                "SELECT source AS [Value] FROM ledger.audit_log ORDER BY source"
            )
            .ToListAsync(Token);
        Assert.Equal(["balances", "streams"], fired);
    }

    // The declarations come after the package's mapping of the header, which keeps its table.
    private sealed class TriggeredLedgerDatabase(DbContextOptions<LedgerDatabase> options)
        : LedgerDatabase(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<LedgerStream>().ToTable(table => table.HasTrigger("audit_streams"));
            modelBuilder.Entity<BalanceRow>().ToTable(table => table.HasTrigger("audit_balances"));
        }
    }
}
