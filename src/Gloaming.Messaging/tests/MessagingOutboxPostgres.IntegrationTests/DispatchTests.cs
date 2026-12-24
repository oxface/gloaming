using System.Text.Json;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using static Gloaming.Messaging.OutboxPostgres.IntegrationTests.OutboxProof;
using static Gloaming.Messaging.OutboxPostgres.IntegrationTests.OutboxRecoveryProof;

namespace Gloaming.Messaging.OutboxPostgres.IntegrationTests;

public sealed class DispatchTests(PostgreSqlFixture postgres)
{
    [Fact]
    public async Task UncommittedMessage_OnDispatch_IsPublishedOnlyAfterTheCallerCommits()
    {
        string connection = await DatabaseAsync(postgres);
        var message = Message();
        var publisher = new RecordingPublisher();
        await using var writer = Context(connection);
        await using var transaction = await writer.Database.BeginTransactionAsync(Token);
        await new PostgresOutbox<OutboxConsumer>(Table).EnqueueAsync(
            transaction.GetDbTransaction(),
            message,
            Token
        );
        await writer.SaveChangesAsync(Token);
        await using (var before = Context(connection))
            Assert.Equal(
                OutboxDispatchResult.NoWork,
                await Dispatcher(before, publisher).DispatchNextAsync(Token)
            );
        Assert.Empty(publisher.Messages);
        await transaction.CommitAsync(Token);
        await using var dispatcherContext = Context(connection);
        Assert.Equal(
            OutboxDispatchResult.Published,
            await Dispatcher(dispatcherContext, publisher).DispatchNextAsync(Token)
        );
        var delivered = Assert.Single(publisher.Messages);
        Assert.Equal(message.MessageId, delivered.MessageId);
        Assert.True(JsonElement.DeepEquals(message.Payload, delivered.Payload));
        Assert.Equal(message.TenantKey, delivered.TenantKey);
        Assert.Equal(message.CorrelationId, delivered.CorrelationId);
        Assert.Equal(message.CausationId, delivered.CausationId);
        Assert.Equal(
            OutboxDispatchResult.NoWork,
            await Dispatcher(dispatcherContext, publisher).DispatchNextAsync(Token)
        );
        var saved = await dispatcherContext.Set<OutboxRow>().AsNoTracking().SingleAsync(Token);
        Assert.NotNull(saved.DispatchedAt);
        Assert.Null(saved.LeaseToken);
        Assert.Null(saved.LeaseUntil);
        Assert.Equal(1, saved.Attempts);
    }

    // The grants docs/outbox-recovery.md names for a dispatcher, and nothing else.
    [Fact]
    public async Task Dispatcher_OnALoginWithSelectAndDeliveryColumnUpdatesOnly_PublishesAndRecordsFailures()
    {
        string connection = await DatabaseAsync(postgres);
        string role = "dispatcher_" + Guid.NewGuid().ToString("N");
        await SqlAsync(
            connection,
            $"""
            CREATE ROLE "{role}" LOGIN PASSWORD 'dispatcher-proof' NOSUPERUSER NOBYPASSRLS;
            GRANT USAGE ON SCHEMA messages TO "{role}";
            GRANT SELECT, UPDATE(lease_token, lease_until, attempts, available_at, dispatched_at, revision,
                failure_count, failures_since_redrive, last_failed_at, last_failure_code, dead_lettered_at)
                ON messages.pending TO "{role}";
            """
        );
        string restricted = new NpgsqlConnectionStringBuilder(connection)
        {
            Username = role,
            Password = "dispatcher-proof",
        }.ConnectionString;

        var published = await EnqueueAsync(connection);
        var publisher = new RecordingPublisher();
        await using (var database = Context(restricted))
            Assert.Equal(
                OutboxDispatchResult.Published,
                await Dispatcher(database, publisher).DispatchNextAsync(Token)
            );
        Assert.Equal(published.MessageId, Assert.Single(publisher.Messages).MessageId);
        Assert.NotNull((await ReadAsync(connection, published.MessageId)).DispatchedAt);

        var stopped = await EnqueueAsync(connection);
        await FailAsync(restricted);
        Assert.Null((await ReadAsync(connection, stopped.MessageId)).DeadLetteredAt);
        await FailAsync(restricted, Stop);
        var letter = await ReadAsync(connection, stopped.MessageId);
        Assert.NotNull(letter.DeadLetteredAt);
        Assert.Equal((2L, "review"), (letter.FailureCount, letter.LastFailureCode));

        foreach (
            string forbidden in new[]
            {
                "UPDATE messages.pending SET payload = '{}'",
                "UPDATE messages.pending SET tenant_key = NULL",
                "UPDATE messages.pending SET route_key = 'other'",
                "UPDATE messages.pending SET redrive_count = 1",
                "UPDATE messages.pending SET last_redriven_at = NULL",
                "INSERT INTO messages.pending DEFAULT VALUES",
                "DELETE FROM messages.pending",
                "TRUNCATE messages.pending",
                "SELECT * FROM messages.business",
            }
        )
            Assert.Equal(
                PostgresErrorCodes.InsufficientPrivilege,
                (
                    await Assert.ThrowsAsync<PostgresException>(() =>
                        SqlAsync(restricted, forbidden)
                    )
                ).SqlState
            );
    }

    [Fact]
    public async Task LockedMessage_OnDispatch_IsSkippedWithoutWaiting()
    {
        string connection = await DatabaseAsync(postgres);
        await EnqueueAsync(connection);
        await using var lockOwner = new NpgsqlConnection(connection);
        await lockOwner.OpenAsync(Token);
        await using var locked = await lockOwner.BeginTransactionAsync(Token);
        await using var command = new NpgsqlCommand(
            "SELECT message_id FROM messages.pending FOR UPDATE",
            lockOwner,
            locked
        );
        await command.ExecuteScalarAsync(Token);
        await using var context = Context(connection);
        var publisher = new RecordingPublisher();
        Assert.Equal(
            OutboxDispatchResult.NoWork,
            await Dispatcher(context, publisher)
                .DispatchNextAsync(Token)
                .WaitAsync(TimeSpan.FromSeconds(5), Token)
        );
        Assert.Empty(publisher.Messages);
        await locked.RollbackAsync(Token);
        Assert.Equal(
            OutboxDispatchResult.Published,
            await Dispatcher(context, publisher).DispatchNextAsync(Token)
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Claim_ActiveThenExpiredAndTaken_IsExclusiveAndFencesTheOldPublisher(
        bool oldFails
    )
    {
        string connection = await DatabaseAsync(postgres);
        var message = await EnqueueAsync(connection);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = new RecordingPublisher
        {
            OnPublish = async (_, cancellation) =>
            {
                entered.SetResult();
                await release.Task.WaitAsync(cancellation);
                if (oldFails)
                    throw new IOException("late transport failure");
            },
        };
        await using var oldContext = Context(connection);
        var oldDispatch = Dispatcher(oldContext, old).DispatchNextAsync(Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        await using var currentContext = Context(connection);
        var current = new RecordingPublisher();
        Assert.Equal(
            OutboxDispatchResult.NoWork,
            await Dispatcher(currentContext, current).DispatchNextAsync(Token)
        );
        await ExpireAsync(connection);
        Assert.Equal(
            OutboxDispatchResult.Published,
            await Dispatcher(currentContext, current).DispatchNextAsync(Token)
        );
        release.SetResult();
        // A late failure finds no fenced row, so it records nothing either way.
        Assert.Equal(OutboxDispatchResult.ClaimLost, await oldDispatch);
        Assert.Equal(message.MessageId, Assert.Single(old.Messages).MessageId);
        Assert.Equal(message.MessageId, Assert.Single(current.Messages).MessageId);
        await using var fresh = Context(connection);
        var saved = await fresh.Set<OutboxRow>().SingleAsync(Token);
        Assert.NotNull(saved.DispatchedAt);
        Assert.Null(saved.LeaseToken);
        Assert.Equal(2, saved.Attempts);
    }

    // A volatile clock can't bound an index scan, so an idle claim over delayed work used to read
    // every pending index entry. The statement clock bounds the scan at the first delayed entry.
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
                            RouteKeys = routed ? routes : null,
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
}
