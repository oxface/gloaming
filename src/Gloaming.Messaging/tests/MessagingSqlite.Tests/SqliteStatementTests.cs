using Gloaming.Messaging.StorageBehaviour;
using Microsoft.Data.Sqlite;

namespace Gloaming.Messaging.Sqlite.Tests;

// The query plans of SQLite's own statements. What the statements do is proven by the shared
// storage suite. Each proof uses its own database file.
public sealed class SqliteStatementTests : IAsyncLifetime
{
    private static readonly StorageTable OutboxTable = SqliteBilling.Outbox;

    private readonly string connection = SqliteBilling.NewDatabase();
    private readonly List<SqliteConnection> opened = [];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        var setup = await OpenAsync();
        await using var command = setup.CreateCommand();
        command.CommandText = SqliteBilling.Ddl;
        await command.ExecuteNonQueryAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var each in opened)
            await each.DisposeAsync();
        SqliteBilling.DeleteDatabase(connection);
    }

    // Retention keeps dispatched rows, so a backlog read that scanned them would cost the
    // retained history on every poll. The statement the read runs, captured with SQLite's trace
    // hook, counts pending rows from the pending index and dead letters from the dead-letter
    // index; no step scans the table itself.
    [Fact]
    public async Task BacklogRead_ByItsSqliteQueryPlan_UsesThePendingAndDeadLetterIndexesWithoutATableScan()
    {
        var session = await OpenAsync();
        var traced = new List<string>();
        SQLitePCL.raw.sqlite3_trace(
            session.Handle,
            (SQLitePCL.strdelegate_trace)((_, statement) => traced.Add(statement)),
            null
        );
        await using (var transaction = session.BeginTransaction(deferred: true))
        {
            await SqliteOutboxDiagnostics.ReadBacklogAsync(
                transaction,
                OutboxTable,
                "route.a",
                Token
            );
            await transaction.CommitAsync(Token);
        }

        SQLitePCL.raw.sqlite3_trace(session.Handle, (SQLitePCL.strdelegate_trace?)null, null);
        await using var plan = session.CreateCommand();
        plan.CommandText =
            "EXPLAIN QUERY PLAN "
            + Assert.Single(traced, text =>
                text.Contains("dead_lettered_at IS NOT NULL", StringComparison.Ordinal)
            );
        var steps = new List<string>();
        await using (var reader = await plan.ExecuteReaderAsync(Token))
            while (await reader.ReadAsync(Token))
                steps.Add(reader.GetString(3));

        string table = $"main.{OutboxTable.Name}";
        Assert.Contains(steps, step =>
            step.StartsWith(
                $"SCAN {table} USING INDEX {OutboxTable.Name}_pending",
                StringComparison.Ordinal
            )
        );
        Assert.Contains(steps, step =>
            step.StartsWith(
                $"SEARCH {table} USING INDEX {OutboxTable.Name}_dead_letters",
                StringComparison.Ordinal
            )
        );
        Assert.DoesNotContain(steps, step => step == $"SCAN {table}");
    }

    private async Task<SqliteConnection> OpenAsync()
    {
        var session = new SqliteConnection(connection);
        opened.Add(session);
        await session.OpenAsync(Token);
        return session;
    }
}
