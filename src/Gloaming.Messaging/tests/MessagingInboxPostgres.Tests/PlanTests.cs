using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using static Gloaming.Messaging.InboxPostgres.Tests.InboxProof;

namespace Gloaming.Messaging.InboxPostgres.Tests;

// The plans PostgreSQL chooses for its own inbox statements over its partial indexes.
public sealed class PlanTests(PostgreSqlFixture postgres)
{
    // A volatile clock cannot bound the scan: the selection would read every delayed entry of the
    // subscription. The statement clock bounds it at the first delayed entry.
    [Fact]
    public async Task IdleSelection_OverADelayedBacklog_ReadsNoDelayedIndexEntries()
    {
        string connection = await DatabaseAsync(postgres);
        await SqlAsync(
            connection,
            """
            INSERT INTO receiver.inbox (subscription_key, producer_key, message_id, message_name, schema_version, payload, available_at)
            SELECT 'render', 'exports', gen_random_uuid(), 'exports.render', 2, '{}'::jsonb,
                clock_timestamp() + interval '1 hour' + g * interval '1 millisecond'
            FROM generate_series(1, 2000) AS g;
            ANALYZE receiver.inbox;
            """
        );
        using var statements = new PostgresStatements(connection);
        await using (var provider = Provider(connection))
            Assert.Equal(new InboxProcessingResult(0, 0), await ProcessAsync(provider));

        var plan = await PostgresStatements.PlanAsync(
            connection,
            statements.Sent("FOR UPDATE SKIP LOCKED"),
            new Dictionary<string, object> { ["subscription"] = "render" },
            Token
        );
        var scan = Assert.Single(plan, node => node.Index is not null);
        Assert.EndsWith(
            "ON receiver.inbox USING btree (subscription_key, available_at, received_at) WHERE ((processed_at IS NULL) AND (dead_lettered_at IS NULL))",
            scan.IndexDefinition
        );
        Assert.Equal(0, scan.RowsRemovedByFilter);
        Assert.Contains("available_at <=", scan.IndexCondition, StringComparison.Ordinal);
    }

    // The read counts every subscription's unfinished deliveries, so it reads both partial indexes
    // whole. While those are few, it must not read the processed deliveries, which retention keeps. With
    // many, PostgreSQL can choose to scan the table.
    [Fact]
    public async Task BacklogRead_OverAProcessedHistory_ReadsOnlyThePendingAndDeadLetterIndexes()
    {
        string connection = await DatabaseAsync(postgres);
        await SqlAsync(
            connection,
            """
            INSERT INTO receiver.inbox (subscription_key, producer_key, message_id, message_name, schema_version, payload, processed_at)
            SELECT 'subscription-' || g % 10, 'exports', gen_random_uuid(), 'exports.render', 2, '{}'::jsonb, clock_timestamp()
            FROM generate_series(1, 20000) AS g;
            INSERT INTO receiver.inbox (subscription_key, producer_key, message_id, message_name, schema_version, payload)
            SELECT 'subscription-' || g % 10, 'exports', gen_random_uuid(), 'exports.render', 2, '{}'::jsonb
            FROM generate_series(1, 200) AS g;
            INSERT INTO receiver.inbox (subscription_key, producer_key, message_id, message_name, schema_version, payload,
                failure_count, failures_since_redrive, last_failed_at, last_failure_code, dead_lettered_at)
            SELECT 'subscription-' || g % 10, 'exports', gen_random_uuid(), 'exports.render', 2, '{}'::jsonb,
                1, 1, clock_timestamp(), 'failed', clock_timestamp()
            FROM generate_series(1, 30) AS g;
            ANALYZE receiver.inbox;
            """
        );
        using var statements = new PostgresStatements(connection);
        await using (var database = Context(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(
                System.Data.IsolationLevel.ReadCommitted,
                Token
            );
            var backlog = await PostgresInboxDiagnostics.ReadBacklogAsync(
                transaction.GetDbTransaction(),
                Inbox,
                Token
            );
            Assert.Equal(10, backlog.Subscriptions.Count);
            Assert.All(backlog.Subscriptions, each =>
                Assert.Equal((20L, 20L, 3L), (each.Waiting, each.Overdue, each.DeadLetters))
            );
        }

        string statement = statements.Sent("statement_timestamp()");
        // It returns another time at each reference.
        Assert.DoesNotContain("clock_timestamp()", statement, StringComparison.Ordinal);
        var plan = await PostgresStatements.PlanAsync(
            connection,
            statement,
            new Dictionary<string, object>(),
            Token
        );
        Assert.DoesNotContain(plan, node => node.Type == "Seq Scan");
        var scans = plan.Where(node => node.Index is not null).ToArray();
        Assert.Equal([200, 30], scans.Select(scan => scan.Rows).OrderDescending());
        Assert.All(scans, scan => Assert.Equal(0, scan.RowsRemovedByFilter));
        Assert.Contains(scans, scan =>
            scan.IndexDefinition!.EndsWith(
                "WHERE ((processed_at IS NULL) AND (dead_lettered_at IS NULL))",
                StringComparison.Ordinal
            )
        );
        Assert.Contains(scans, scan =>
            scan.IndexDefinition!.EndsWith(
                "WHERE ((processed_at IS NULL) AND (dead_lettered_at IS NOT NULL))",
                StringComparison.Ordinal
            )
        );
    }

    // The batch filters one lane by processing time and takes the oldest receipts first.
    // The inbox DDL creates the partial index that can serve exactly that, so an index
    // scan returns those receipts in order and can stop at the batch limit.
    [Fact]
    public async Task RetentionCandidateScan_OfOneLane_UsesTheProcessedPartialIndex()
    {
        string connection = await DatabaseAsync(postgres);
        await SqlAsync(
            connection,
            """
            INSERT INTO receiver.inbox (subscription_key, producer_key, message_id, message_name, schema_version, payload, processed_at)
            SELECT 'render', CASE WHEN g % 2 = 0 THEN 'exports' ELSE 'other' END, gen_random_uuid(), 'exports.render', 2,
                '{}'::jsonb, timestamptz '2020-01-01Z' - g * interval '1 second'
            FROM generate_series(1, 2000) AS g;
            ANALYZE receiver.inbox;
            """
        );
        using var statements = new PostgresStatements(connection);
        await using (var database = Context(connection))
            Assert.Equal(
                1,
                await database.DeleteProcessedAsync("render", "exports", Cutoff, 1, Token)
            );

        var plan = await PostgresStatements.PlanAsync(
            connection,
            statements.Sent("DELETE FROM"),
            new Dictionary<string, object>
            {
                ["subscription"] = "render",
                ["producer"] = "exports",
                ["cutoff"] = Cutoff,
                ["batch"] = 10,
            },
            Token
        );
        // The DELETE then joins its candidates by primary key; only the candidate scan bounds
        // the processing time.
        var scan = Assert.Single(plan, node =>
            node.IndexCondition?.Contains("processed_at <", StringComparison.Ordinal) == true
        );
        Assert.EndsWith(
            "ON receiver.inbox USING btree (subscription_key, producer_key, processed_at, message_id) WHERE ((processed_at IS NOT NULL) AND (dead_lettered_at IS NULL))",
            scan.IndexDefinition
        );
    }
}
