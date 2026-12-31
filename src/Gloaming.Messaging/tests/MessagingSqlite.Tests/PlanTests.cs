using Gloaming.Messaging.StorageBehaviour;
using Microsoft.Data.Sqlite;

namespace Gloaming.Messaging.Sqlite.Tests;

// The plans SQLite chooses for its own statements. What the statements do is proven by the shared
// storage suite. Each proof uses its own database file.
public sealed class PlanTests : IAsyncLifetime
{
    private static readonly StorageTable OutboxTable = SqliteBilling.Outbox;

    private readonly string _connection = SqliteBilling.NewDatabase();
    private readonly List<SqliteConnection> _opened = [];

    private const string RandomId =
        "lower(printf('%s-%s-%s-%s-%s', hex(randomblob(4)), hex(randomblob(2)), hex(randomblob(2)), hex(randomblob(2)), hex(randomblob(6))))";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        var setup = await OpenAsync();
        await ExecuteAsync(setup, SqliteBilling.Ddl);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var each in _opened)
            await each.DisposeAsync();
        SqliteBilling.DeleteDatabase(_connection);
    }

    // Retention keeps dispatched rows, so a backlog read that scanned them would cost the
    // retained history on every poll. The statement the read runs, captured with SQLite's trace
    // hook, counts pending rows from the pending index and dead letters from the dead-letter
    // index; no step scans the table itself.
    [Fact]
    public async Task BacklogRead_ByItsSqliteQueryPlan_UsesThePendingAndDeadLetterIndexesWithoutATableScan()
    {
        var session = await OpenAsync();
        var traced = await TraceAsync(session, transaction =>
            SqliteOutboxDiagnostics.ReadBacklogAsync(transaction, OutboxTable, "route.a", Token)
        );
        var steps = await PlanAsync(
            session,
            Assert.Single(traced, text =>
                text.Contains("dead_lettered_at IS NOT NULL", StringComparison.Ordinal)
            )
        );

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

    // The same for the reads of the inbox and the due intents, over every subscription and scope.
    // Processed deliveries and closed occurrences are the retained history here: 20,000 rows in each
    // table, with few others. ANALYZE tells the planner so.
    [Fact]
    public async Task InboxAndDueIntentBacklogReads_BySqliteQueryPlan_ReadOnlyTheIndexesOfUnfinishedWork()
    {
        var session = await OpenAsync();
        await ExecuteAsync(session, SqliteScheduling.Ddl);
        await SeedHistoryAsync(session);
        var inbox = await TraceAsync(session, async transaction =>
        {
            var backlog = await SqliteInboxDiagnostics.ReadBacklogAsync(
                transaction,
                SqliteBilling.Inbox,
                Token
            );
            Assert.Equal(10, backlog.Subscriptions.Count);
            Assert.Equal(200, backlog.Subscriptions.Sum(each => each.Waiting));
            Assert.Equal(30, backlog.Subscriptions.Sum(each => each.DeadLetters));
        });
        var intents = await TraceAsync(session, async transaction =>
        {
            var backlog = await SqliteDueIntentDiagnostics.ReadBacklogAsync(
                transaction,
                SqliteScheduling.DueIntents,
                Token
            );
            Assert.Equal(10, backlog.Scopes.Count);
            Assert.Equal(200, backlog.Scopes.Sum(each => each.Pending));
        });

        Assert.Equal(
            [
                $"SCAN main.{SqliteBilling.Inbox.Name} USING INDEX {SqliteBilling.Inbox.Name}_pending",
                $"SCAN main.{SqliteBilling.Inbox.Name} USING INDEX {SqliteBilling.Inbox.Name}_dead_letters",
            ],
            await ReadsAsync(inbox, SqliteBilling.Inbox)
        );
        Assert.Equal(
            [
                $"SCAN main.{SqliteScheduling.DueIntents.Name} USING COVERING INDEX {SqliteScheduling.DueIntents.Name}_pending",
            ],
            await ReadsAsync(intents, SqliteScheduling.DueIntents)
        );

        // The steps that read the table or one of its indexes.
        async Task<IEnumerable<string>> ReadsAsync(List<string> traced, StorageTable table) =>
            (
                await PlanAsync(
                    session,
                    Assert.Single(traced, text => text.StartsWith("WITH", StringComparison.Ordinal))
                )
            ).Where(step => step.Contains(table.Name, StringComparison.Ordinal));
    }

    // Each claim takes the first eligible row of the pending index, in that index's order, and sorts
    // nothing: a sort would cost the whole backlog on every message.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OutboxClaim_ByItsSqliteQueryPlan_WalksThePendingIndexInOrder(
        bool selectsRoutes
    )
    {
        var session = await OpenAsync();
        var dispatcher = new SqliteOutboxDispatcher<PlanTests>(
            OutboxTable,
            new RecordingPublisher(),
            new()
            {
                LeaseDuration = TimeSpan.FromSeconds(30),
                RetryDelay = TimeSpan.Zero,
                Routes = selectsRoutes
                    ? new OutboxRoutes.Only(["route.a", "route.b"])
                    : new OutboxRoutes.Every(),
            }
        );
        var traced = await TraceAsync(session, () => dispatcher.DispatchAsync(session, 1, Token));
        var steps = await PlanAsync(
            session,
            Assert.Single(traced, text => text.StartsWith("UPDATE", StringComparison.Ordinal))
        );

        Assert.Contains(steps, step =>
            step.Contains($"USING INDEX {OutboxTable.Name}_pending", StringComparison.Ordinal)
        );
        Assert.DoesNotContain(steps, step =>
            step.Contains("TEMP B-TREE", StringComparison.Ordinal)
        );
    }

    // A claim stops reading the pending index at its size, sorts nothing and finds its rows
    // by key, and so does the completion. The publisher gets the messages in the queue's order, in
    // which SQLite doesn't return them.
    [Fact]
    public async Task DispatchStatements_BySqliteQueryPlan_WalkThePendingIndexAndFindRowsByKey()
    {
        var session = await OpenAsync();
        await ExecuteAsync(
            session,
            $$"""
            WITH RECURSIVE numbers (n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM numbers WHERE n < 2000)
            INSERT INTO "main"."billing""outbox"
              (message_id, route_key, message_name, schema_version, payload, attempts, available_at, queued_at)
            SELECT {{RandomId}}, 'route', 'name', 1, '{}', 0, 2000 - n / 10, 10 - n % 10 / 5 FROM numbers
            """
        );
        var publisher = new RecordingPublisher();
        var dispatcher = new SqliteOutboxDispatcher<PlanTests>(OutboxTable, publisher, new());
        var queue = await QueueAsync(session);
        foreach (int size in new[] { 1, 10, 100, 1000 })
        {
            int before = publisher.Messages.Count;
            var traced = await TraceAsync(session, () =>
                dispatcher.DispatchAsync(session, size, Token)
            );

            Assert.Equal(
                queue.Skip(before).Take(size),
                publisher.Messages.Skip(before).Select(message => message.MessageId)
            );
            string[] statements =
            [
                .. traced.Where(text => text.StartsWith("UPDATE", StringComparison.Ordinal)),
            ];
            Assert.Equal(2, statements.Length);
            var claim = await PlanAsync(session, statements[0]);
            Assert.Contains(claim, step =>
                step.Contains($"USING INDEX {OutboxTable.Name}_pending", StringComparison.Ordinal)
            );
            foreach (var steps in new[] { claim, await PlanAsync(session, statements[1]) })
            {
                Assert.Contains(steps, step =>
                    step.EndsWith("(message_id=?)", StringComparison.Ordinal)
                );
                Assert.DoesNotContain(steps, step =>
                    step.Contains("TEMP B-TREE", StringComparison.Ordinal)
                    || step.EndsWith(OutboxTable.Name, StringComparison.Ordinal)
                );
            }
        }
    }

    // An inbox step holds the only write lock, so it must not read the whole backlog: it
    // walks the pending index in order and sorts only deliveries that the index can't tell apart.
    [Theory]
    [InlineData(10)]
    [InlineData(100)]
    public async Task ProcessingStep_BySqliteQueryPlan_WalksThePendingIndexInOrder(int batchSize)
    {
        var session = await OpenAsync();
        var processor = new SqliteInboxProcessor<PlanTests>(SqliteBilling.Inbox, TimeSpan.Zero);
        var traced = await TraceAsync(session, transaction =>
            processor.ProcessAsync(
                transaction,
                "billing",
                new RecordingHandler<PlanTests>(),
                batchSize,
                Token
            )
        );
        string selection = Assert.Single(traced, text =>
            text.StartsWith("SELECT", StringComparison.Ordinal)
        );

        Assert.EndsWith($"LIMIT {batchSize}", selection.TrimEnd());
        Assert.Equal(
            [
                $"SEARCH main.{SqliteBilling.Inbox.Name} USING INDEX {SqliteBilling.Inbox.Name}_pending (subscription_key=? AND available_at<?)",
                "USE TEMP B-TREE FOR LAST 2 TERMS OF ORDER BY",
            ],
            await PlanAsync(session, selection)
        );
    }

    // A releaser polls beside a scope's whole backlog and history, holding the only write lock. Its
    // statements and retention's walk the partial index in order from the scope's earliest row and
    // stop at the maximum, so they sort nothing they don't take and scan no table.
    [Fact]
    public async Task DueIntentReleaseAndRetention_BySqliteQueryPlan_WalkTheirIndexInOrder()
    {
        var session = await OpenAsync();
        await ExecuteAsync(session, SqliteScheduling.Ddl);
        var intents = new SqliteDueIntents<PlanTests>(SqliteScheduling.DueIntents, OutboxTable);
        var now = DateTimeOffset.UnixEpoch;
        var release = await TraceAsync(session, transaction =>
            intents.ReleaseAsync(transaction, "billing", now, 10, Token)
        );
        var retention = await TraceAsync(session, transaction =>
            SqliteDueIntentRetention.DeleteClosedBatchAsync(
                transaction,
                SqliteScheduling.DueIntents,
                "billing",
                now,
                10,
                Token
            )
        );

        string[] selections =
        [
            .. release.Where(text => text.Contains("due_at <=", StringComparison.Ordinal)),
            Assert.Single(retention, text =>
                text.Contains("closed_at <", StringComparison.Ordinal)
            ),
        ];
        Assert.Equal(3, selections.Length);
        foreach (string statement in selections)
        {
            var steps = await PlanAsync(session, statement);
            int selection = steps.FindIndex(step =>
                step.Contains("INDEX due\"intents_", StringComparison.Ordinal)
                && step.EndsWith("_at<?)", StringComparison.Ordinal)
            );
            Assert.True(selection >= 0, string.Join('\n', steps));
            Assert.DoesNotContain(steps, step =>
                step == $"SCAN {SqliteScheduling.DueIntents.Name}"
            );
            Assert.DoesNotContain(steps, step =>
                step.Contains("TEMP B-TREE", StringComparison.Ordinal)
            );
        }
    }

    // In the inbox 30 dead letters, 200 waiting and 20,000 processed deliveries, and 200 pending and
    // 20,000 closed occurrences.
    private static Task SeedHistoryAsync(SqliteConnection session) =>
        ExecuteAsync(
            session,
            $$"""
            WITH RECURSIVE numbers (n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM numbers WHERE n < 20230)
            INSERT INTO "main"."{{Quoted(SqliteBilling.Inbox)}}"
              (subscription_key, producer_key, message_id, receipt_id, message_name, schema_version, payload, processed_at,
               failure_count, failures_since_redrive, last_failed_at, last_failure_code, dead_lettered_at)
            SELECT 'subscription-' || (n % 10), 'orders', {{RandomId}}, {{RandomId}}, 'name', 1, '{}', iif(n > 230, 1, NULL),
              n <= 30, n <= 30, iif(n <= 30, 1, NULL), iif(n <= 30, 'failed', NULL), iif(n <= 30, 1, NULL)
            FROM numbers;
            WITH RECURSIVE numbers (n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM numbers WHERE n < 20200)
            INSERT INTO "main"."{{Quoted(SqliteScheduling.DueIntents)}}"
              (scope_key, schedule_id, occurrence_id, due_at, state, closed_at, message_id, route_key, message_name, schema_version, payload)
            SELECT 'scope-' || (n % 10), {{RandomId}}, {{RandomId}}, n, iif(n > 200, 2, 1), iif(n > 200, 1, NULL),
              {{RandomId}}, 'route', 'name', 1, '{}'
            FROM numbers;
            ANALYZE;
            """
        );

    private static string Quoted(StorageTable table) =>
        table.Name.Replace("\"", "\"\"", StringComparison.Ordinal);

    // The statements one operation sends, with their values, captured with SQLite's trace hook.
    private static Task<List<string>> TraceAsync(
        SqliteConnection session,
        Func<SqliteTransaction, Task> operation
    ) => TraceAsync(session, async () =>
        {
            await using var transaction = session.BeginTransaction(deferred: true);
            await operation(transaction);
            await transaction.CommitAsync(Token);
        });

    private static async Task<List<string>> TraceAsync(
        SqliteConnection session,
        Func<Task> operation
    )
    {
        var traced = new List<string>();
        SQLitePCL.raw.sqlite3_trace(
            session.Handle,
            (SQLitePCL.strdelegate_trace)((_, statement) => traced.Add(statement)),
            null
        );
        await operation();
        SQLitePCL.raw.sqlite3_trace(session.Handle, (SQLitePCL.strdelegate_trace?)null, null);
        return traced;
    }

    private static async Task<List<string>> PlanAsync(SqliteConnection session, string statement)
    {
        await using var plan = session.CreateCommand();
        plan.CommandText = "EXPLAIN QUERY PLAN " + statement;
        var steps = new List<string>();
        await using var reader = await plan.ExecuteReaderAsync(Token);
        while (await reader.ReadAsync(Token))
            steps.Add(reader.GetString(3));

        return steps;
    }

    private static async Task<List<Guid>> QueueAsync(SqliteConnection session)
    {
        await using var command = session.CreateCommand();
        command.CommandText =
            "SELECT message_id FROM \"billing\"\"outbox\" ORDER BY available_at, queued_at, rowid";
        var queue = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(Token);
        while (await reader.ReadAsync(Token))
            queue.Add(reader.GetGuid(0));

        return queue;
    }

    private static async Task ExecuteAsync(SqliteConnection session, string sql)
    {
        await using var command = session.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Token);
    }

    private async Task<SqliteConnection> OpenAsync()
    {
        var session = new SqliteConnection(_connection);
        _opened.Add(session);
        await session.OpenAsync(Token);
        return session;
    }
}
