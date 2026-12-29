using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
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
