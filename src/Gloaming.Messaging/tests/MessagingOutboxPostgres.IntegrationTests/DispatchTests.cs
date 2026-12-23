using System.Text.Json;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using static Gloaming.Messaging.OutboxPostgres.IntegrationTests.OutboxProof;

namespace Gloaming.Messaging.OutboxPostgres.IntegrationTests;

public sealed class DispatchTests(PostgreSqlFixture postgres)
{
    [Fact]
    public async Task ClaimIgnoresUncommittedWorkAndPublishesOnlyAfterTheProducerCommits()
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

    [Fact]
    public async Task RowLockedByAnotherTransactionIsSkippedWithoutWaiting()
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
    public async Task ActiveClaimIsExclusiveAndAnExpiredPublisherCannotCompleteOrDeferItsSuccessor(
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
    public async Task IdleClaimOverADelayedBacklogReadsNoDelayedIndexEntries(bool routed)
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
                        new(TimeSpan.FromSeconds(30), TimeSpan.Zero)
                        {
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
    public async Task ClaimOverADeepEligibleBacklogNeedsNoSort()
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
                        new(TimeSpan.FromSeconds(30), TimeSpan.Zero)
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
