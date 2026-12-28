using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Npgsql;
using static Gloaming.Messaging.OutboxPostgres.Tests.OutboxProof;
using static Gloaming.Messaging.OutboxPostgres.Tests.OutboxRecoveryProof;

namespace Gloaming.Messaging.OutboxPostgres.Tests;

// The plans PostgreSQL chooses for its own outbox statements over its partial indexes.
public sealed class PlanTests(PostgreSqlFixture postgres)
{
    private static readonly DateTimeOffset Cutoff = new(2020, 1, 2, 0, 0, 0, TimeSpan.Zero);

    // Retention keeps dispatched rows, so a read that scanned them would cost the retained
    // history on every poll. Both counts use a partial index, and no dispatched row is read.
    [Fact]
    public async Task BacklogRead_OverADispatchedHistory_UsesThePendingAndDeadLetterIndexesWithoutATableScan()
    {
        string connection = await DatabaseAsync(postgres);
        await SqlAsync(
            connection,
            """
            INSERT INTO messages.pending (message_id, route_key, message_name, schema_version, payload, attempts, dispatched_at)
            SELECT gen_random_uuid(), 'exports', 'exports.render', 2, '{}'::jsonb, 1, clock_timestamp()
            FROM generate_series(1, 10000);
            INSERT INTO messages.pending (message_id, route_key, message_name, schema_version, payload, attempts)
            SELECT gen_random_uuid(), CASE WHEN g % 2 = 0 THEN 'exports' ELSE 'other' END, 'exports.render', 2, '{}'::jsonb, 0
            FROM generate_series(1, 20) AS g;
            INSERT INTO messages.pending (message_id, route_key, message_name, schema_version, payload, attempts,
                failure_count, failures_since_redrive, last_failed_at, last_failure_code, dead_lettered_at)
            SELECT gen_random_uuid(), 'exports', 'exports.render', 2, '{}'::jsonb, 1, 1, 1, clock_timestamp(), 'failed', clock_timestamp()
            FROM generate_series(1, 3);
            ANALYZE messages.pending;
            """
        );
        using var statements = new PostgresStatements(connection);
        await using (var database = Context(connection))
        {
            var snapshot = await database.ReadBacklogAsync("exports", Token);
            Assert.Equal(10, snapshot.Pending);
            Assert.Equal(3, snapshot.DeadLetters);
        }

        var plan = await PostgresStatements.PlanAsync(
            connection,
            statements.Sent("statement_timestamp()"),
            new Dictionary<string, object> { ["route"] = "exports" },
            Token
        );
        Assert.DoesNotContain(plan, node => node.Type == "Seq Scan");
        Assert.Contains(plan, node =>
            node.IndexDefinition?.EndsWith(
                "WHERE ((dispatched_at IS NULL) AND (dead_lettered_at IS NULL))",
                StringComparison.Ordinal
            ) == true
        );
        Assert.Contains(plan, node =>
            node.IndexDefinition?.EndsWith(
                "WHERE ((dispatched_at IS NULL) AND (dead_lettered_at IS NOT NULL))",
                StringComparison.Ordinal
            ) == true
        );
        Assert.DoesNotContain(plan, node =>
            node.IndexDefinition?.EndsWith(
                "WHERE (dispatched_at IS NOT NULL)",
                StringComparison.Ordinal
            ) == true
        );
    }

    // A volatile clock cannot bound the scan: the claim would read every delayed entry. The
    // statement clock bounds it at the first delayed entry.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IdleClaim_OverADelayedBacklog_ReadsNoDelayedIndexEntries(bool routed)
    {
        string connection = await DatabaseAsync(postgres);
        await SqlAsync(
            connection,
            """
            INSERT INTO messages.pending (message_id, route_key, message_name, schema_version, payload, attempts, available_at)
            SELECT gen_random_uuid(), 'exports', 'exports.render', 2, '{}'::jsonb, 0,
                clock_timestamp() + interval '1 hour' + g * interval '1 millisecond'
            FROM generate_series(1, 2000) AS g;
            ANALYZE messages.pending;
            """
        );
        string[] routes = ["exports"];
        using var statements = new PostgresStatements(connection);
        await using (var database = Context(connection))
            Assert.Equal(
                OutboxDispatchResult.NoWork,
                await RegisteredDispatcher
                    .Create(
                        database,
                        new RecordingPublisher(),
                        new()
                        {
                            LeaseDuration = TimeSpan.FromSeconds(30),
                            RetryDelay = TimeSpan.Zero,
                            Routes = routed
                                ? new OutboxRoutes.Only(routes)
                                : new OutboxRoutes.Every(),
                        }
                    )
                    .DispatchNextAsync(Token)
            );

        var parameters = new Dictionary<string, object>
        {
            ["token"] = Guid.NewGuid(),
            ["duration"] = TimeSpan.FromSeconds(30),
        };
        if (routed)
            parameters["routeKeys"] = routes;

        var plan = await PostgresStatements.PlanAsync(
            connection,
            statements.Sent("FOR UPDATE SKIP LOCKED"),
            parameters,
            Token
        );
        // The UPDATE joins its candidate by primary key; the pending index chooses the candidate.
        var scan = Assert.Single(plan, node =>
            node.IndexDefinition?.EndsWith(
                "ON messages.pending USING btree (available_at, queued_at, message_id) WHERE ((dispatched_at IS NULL) AND (dead_lettered_at IS NULL))",
                StringComparison.Ordinal
            ) == true
        );
        Assert.Equal(0, scan.RowsRemovedByFilter);
        Assert.Contains("available_at <=", scan.IndexCondition, StringComparison.Ordinal);
    }

    // The pending index has the claim's order, so a deep eligible backlog is claimed from the
    // index's first entry without sorting the backlog.
    [Fact]
    public async Task Claim_OverADeepEligibleBacklog_NeedsNoSort()
    {
        string connection = await DatabaseAsync(postgres);
        await SqlAsync(
            connection,
            """
            INSERT INTO messages.pending (message_id, route_key, message_name, schema_version, payload, attempts, available_at, queued_at)
            SELECT gen_random_uuid(), 'exports', 'exports.render', 2, '{}'::jsonb, 0,
                clock_timestamp() - interval '1 hour' + (g / 10) * interval '1 millisecond',
                clock_timestamp() - interval '2 hours' + (g % 10) * interval '1 millisecond'
            FROM generate_series(1, 20000) AS g;
            ANALYZE messages.pending;
            """
        );
        using var statements = new PostgresStatements(connection);
        await using (var database = Context(connection))
            Assert.Equal(
                OutboxDispatchResult.Published,
                await RegisteredDispatcher
                    .Create(
                        database,
                        new RecordingPublisher(),
                        new()
                        {
                            LeaseDuration = TimeSpan.FromSeconds(30),
                            RetryDelay = TimeSpan.Zero,
                        }
                    )
                    .DispatchNextAsync(Token)
            );

        var plan = await PostgresStatements.PlanAsync(
            connection,
            statements.Sent("FOR UPDATE SKIP LOCKED"),
            new Dictionary<string, object>
            {
                ["token"] = Guid.NewGuid(),
                ["duration"] = TimeSpan.FromSeconds(30),
            },
            Token
        );
        Assert.DoesNotContain(plan, node => node.Type.Contains("Sort", StringComparison.Ordinal));
        Assert.Contains(plan, node =>
            node.IndexDefinition?.EndsWith(
                "ON messages.pending USING btree (available_at, queued_at, message_id) WHERE ((dispatched_at IS NULL) AND (dead_lettered_at IS NULL))",
                StringComparison.Ordinal
            ) == true
        );
    }

    // A batch claim stops reading the pending index at its size and finds each row it takes by key.
    // It sorts only those rows, for the order of the result, and never the backlog. The completion
    // finds its rows by key too. The payloads have a width at which looking up 1,000 rows costs
    // less than reading the table.
    [Fact]
    public async Task BatchStatements_OverADeepEligibleBacklog_ReadOnlyTheRowsTheyTake()
    {
        string connection = await DatabaseAsync(postgres);
        await SqlAsync(
            connection,
            """
            INSERT INTO messages.pending (message_id, route_key, message_name, schema_version, payload, attempts, available_at, queued_at)
            SELECT gen_random_uuid(), 'exports', 'exports.render', 2, to_jsonb(repeat('x', 1000)), 0,
                clock_timestamp() - interval '1 hour' + (g / 10) * interval '1 millisecond',
                clock_timestamp() - interval '2 hours' + (g % 10) * interval '1 millisecond'
            FROM generate_series(1, 20000) AS g;
            ANALYZE messages.pending;
            """
        );
        var options = new OutboxDispatchOptions { LeaseDuration = TimeSpan.FromSeconds(30) };
        foreach (int size in new[] { 10, 100, 1000 })
        {
            var publisher = new RecordingPublisher();
            using var statements = new PostgresStatements(connection);
            await using (var session = new NpgsqlConnection(connection))
            {
                await session.OpenAsync(Token);
                Assert.Equal(
                    new OutboxBatchResult(size, 0, 0),
                    await new PostgresOutboxDispatcher<OutboxConsumer>(
                        Table,
                        publisher,
                        options
                    ).DispatchBatchAsync(session, size, Token)
                );
            }

            var claim = await PostgresStatements.PlanAsync(
                connection,
                statements.Sent("SKIP LOCKED"),
                new Dictionary<string, object>
                {
                    ["token"] = Guid.NewGuid(),
                    ["duration"] = options.LeaseDuration,
                },
                Token
            );
            Assert.DoesNotContain(claim, node => node.Type == "Seq Scan");
            var order = Assert.Single(claim, node =>
                node.Type.Contains("Sort", StringComparison.Ordinal)
            );
            Assert.Equal(size, order.Rows);
            var pending = Assert.Single(claim, node =>
                node.IndexDefinition?.EndsWith(
                    "ON messages.pending USING btree (available_at, queued_at, message_id) WHERE ((dispatched_at IS NULL) AND (dead_lettered_at IS NULL))",
                    StringComparison.Ordinal
                ) == true
            );
            Assert.Equal(size, pending.Rows);
            Assert.Contains(claim, node =>
                node.IndexCondition == "(message_id = candidate.message_id)"
            );

            var completion = await PostgresStatements.PlanAsync(
                connection,
                statements.Sent("SET dispatched_at"),
                new Dictionary<string, object>
                {
                    ["token"] = Guid.NewGuid(),
                    ["ids"] = publisher.Messages.Select(message => message.MessageId).ToArray(),
                },
                Token
            );
            Assert.DoesNotContain(completion, node => node.Type == "Seq Scan");
            var keys = completion.Where(node => node.Index is not null).ToArray();
            Assert.Equal(2, keys.Length);
            Assert.All(keys, node =>
                Assert.StartsWith("(message_id = ", node.IndexCondition, StringComparison.Ordinal)
            );
        }
    }

    // The batch filters one route by completion time and takes the oldest rows first.
    // The storage DDL creates the partial index that can serve exactly that, so an index
    // scan returns those rows in order and can stop at the batch limit.
    [Fact]
    public async Task RetentionCandidateScan_OfOneRoute_UsesTheDispatchedPartialIndex()
    {
        string connection = await DatabaseAsync(postgres);
        await SqlAsync(
            connection,
            """
            INSERT INTO messages.pending (message_id, route_key, message_name, schema_version, payload, attempts, dispatched_at)
            SELECT gen_random_uuid(), CASE WHEN g % 2 = 0 THEN 'exports' ELSE 'other' END, 'exports.render', 2,
                '{}'::jsonb, 1, timestamptz '2020-01-01Z' - g * interval '1 second'
            FROM generate_series(1, 2000) AS g;
            ANALYZE messages.pending;
            """
        );
        using var statements = new PostgresStatements(connection);
        await using (var database = Context(connection))
            Assert.Equal(1, await database.DeleteCompletedBatchAsync("exports", Cutoff, 1, Token));

        var plan = await PostgresStatements.PlanAsync(
            connection,
            statements.Sent("DELETE FROM"),
            new Dictionary<string, object>
            {
                ["route"] = "exports",
                ["cutoff"] = Cutoff,
                ["batch"] = 10,
            },
            Token
        );
        // The DELETE then joins its candidates by primary key; only the candidate scan bounds
        // the completion time.
        var scan = Assert.Single(plan, node =>
            node.IndexCondition?.Contains("dispatched_at <", StringComparison.Ordinal) == true
        );
        Assert.EndsWith(
            "ON messages.pending USING btree (route_key, dispatched_at, message_id) WHERE (dispatched_at IS NOT NULL)",
            scan.IndexDefinition
        );
        Assert.Contains(
            "(route_key)::text = 'exports'",
            scan.IndexCondition,
            StringComparison.Ordinal
        );
    }
}
