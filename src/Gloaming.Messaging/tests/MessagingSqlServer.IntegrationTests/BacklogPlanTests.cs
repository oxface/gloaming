using System.Data.Common;
using System.Xml.Linq;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// The plans of the inbox and due-intent backlog reads on a large table. The reads don't return a plan,
// so the test takes the command that each sends and repeats it.
public sealed class BacklogPlanTests(SqlServerFixture sqlServer) : DueIntentSuite<BillingStore>
{
    private const string Numbers = """
        (SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS n
        FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b) AS rows
        """;

    private static readonly XNamespace Plans =
        "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    // Processed deliveries are the history that retention keeps. The index on dead letters doesn't hold
    // processed_at, so SQL Server looks each dead letter up in the table. With a hundred dead letters for each of the ten
    // subscriptions it would scan the table instead if the read let it choose.
    [Theory]
    [InlineData(3)]
    [InlineData(100)]
    public async Task InboxBacklogRead_OverAProcessedHistory_ReadsNoProcessedDelivery(
        long deadLetters
    )
    {
        await using var harness = await SqlServerScheduling.CreateAsync<BillingStore>(sqlServer);
        string table = harness.Storage.InboxTable;
        long stopped = 10 * deadLetters;
        await harness.ExecuteAsync(
            $$"""
            INSERT INTO {{table}} (subscription_key, producer_key, message_id, message_name, schema_version, payload, processed_at,
                failure_count, failures_since_redrive, last_failed_at, last_failure_code, dead_lettered_at)
            SELECT CONCAT(N'subscription-', n % 10), N'orders', NEWID(), N'name', 1, N'{"text":"' + REPLICATE(N'a', 200) + N'"}',
                CASE WHEN n > {{stopped + 200}} THEN SYSDATETIMEOFFSET() END,
                CASE WHEN n <= {{stopped}} THEN 1 ELSE 0 END, CASE WHEN n <= {{stopped}} THEN 1 ELSE 0 END,
                CASE WHEN n <= {{stopped}} THEN SYSDATETIMEOFFSET() END, CASE WHEN n <= {{stopped}} THEN N'failed' END,
                CASE WHEN n <= {{stopped}} THEN SYSDATETIMEOFFSET() END
            FROM {{Numbers}};
            UPDATE STATISTICS {{table}} WITH FULLSCAN;
            """
        );

        var reads = await ReadsAsync(harness, async transaction =>
        {
            var backlog = await harness.Storage.InboxBacklogAsync(transaction);
            Assert.Equal(10, backlog.Subscriptions.Count);
            Assert.All(backlog.Subscriptions, each =>
                Assert.Equal(
                    (20L, 20L, deadLetters),
                    (each.Waiting, each.Overdue, each.DeadLetters)
                )
            );
        });

        Assert.Equal(
            [("[ix_dead_letters]", stopped), ("[ix_pending]", 200L), ("[ix_received]", stopped)],
            reads
        );
    }

    // Closed occurrences are the history that retention keeps.
    [Fact]
    public async Task DueIntentBacklogRead_OverAClosedHistory_ReadsOnlyThePendingIndex()
    {
        await using var harness = await SqlServerScheduling.CreateAsync<BillingStore>(sqlServer);
        await harness.ExecuteAsync(
            $"""
            INSERT INTO {harness.DueIntentTable} (scope_key, schedule_id, occurrence_id, due_at, state, closed_at, message_id, route_key, message_name, schema_version, payload)
            SELECT CONCAT(N'scope-', n % 10), NEWID(), NEWID(), '2020-01-01', CASE WHEN n > 200 THEN 2 ELSE 1 END,
                CASE WHEN n > 200 THEN SYSDATETIMEOFFSET() END, NEWID(), N'route', N'name', 1, N'"' + REPLICATE(N'a', 200) + N'"'
            FROM {Numbers};
            UPDATE STATISTICS {harness.DueIntentTable} WITH FULLSCAN;
            """
        );

        var reads = await ReadsAsync(harness, async transaction =>
        {
            var backlog = await harness.BacklogAsync(transaction);
            Assert.Equal(10, backlog.Scopes.Count);
            Assert.All(backlog.Scopes, scope =>
                Assert.Equal((20L, 20L), (scope.Pending, scope.Late))
            );
        });

        Assert.Equal([("[ix_pending]", 200L)], reads);
    }

    // The rows that the read's one command takes from each index, by its actual plan.
    private static async Task<IEnumerable<(string Index, long Rows)>> ReadsAsync(
        SqlServerScheduling.Harness<BillingStore> harness,
        Func<DbTransaction, Task> read
    )
    {
        await using var transaction = await harness.Storage.BeginAsync();
        List<SqlCommand> sent = [];
        using (
            new BeforeCommand(
                command => command.Transaction == transaction.Transaction,
                command => sent.Add(command.Clone())
            )
        )
            await read(transaction.Transaction);

        var repeated = Assert.Single(sent);
        repeated.Connection = (SqlConnection)transaction.Transaction.Connection!;
        repeated.Transaction = (SqlTransaction)transaction.Transaction;
        await harness.ExecuteAsync("SET STATISTICS XML ON", transaction);
        List<XElement> plans = [];
        await using (var reader = await repeated.ExecuteReaderAsync(Token))
            do while (await reader.ReadAsync(Token))
                if (reader.GetName(0).Contains("Showplan", StringComparison.Ordinal))
                    plans.Add(XElement.Parse(reader.GetString(0)));
            while (await reader.NextResultAsync(Token));

        await harness.ExecuteAsync("SET STATISTICS XML OFF", transaction);
        return plans
            .SelectMany(plan => plan.Descendants(Plans + "RelOp"))
            .Where(step => step.Element(Plans + "IndexScan") is not null)
            .Select(step =>
                (
                    Index: step.Element(Plans + "IndexScan")!
                        .Element(Plans + "Object")!
                        .Attribute("Index")!
                        .Value,
                    Rows: step.Element(Plans + "RunTimeInformation")!
                        .Elements()
                        .Sum(thread =>
                            (long?)thread.Attribute("ActualRowsRead")
                            ?? (long?)thread.Attribute("ActualRows")
                            ?? 0
                        )
                )
            )
            .OrderBy(each => each.Index, StringComparer.Ordinal);
    }
}
