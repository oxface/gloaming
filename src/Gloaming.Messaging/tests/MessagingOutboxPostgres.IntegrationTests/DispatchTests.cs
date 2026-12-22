using System.Text.Json;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Time.Testing;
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

    [Fact]
    public async Task PublicationFailureUsesDatabaseRetryTimeAndPropagatesItsOriginalError()
    {
        string connection = await DatabaseAsync(postgres);
        await EnqueueAsync(connection);
        var expected = new IOException("publisher unavailable");
        var failed = new RecordingPublisher { OnPublish = (_, _) => Task.FromException(expected) };
        await using (var context = Context(connection))
            Assert.Equal(
                OutboxDispatchResult.FailureRecorded,
                await Dispatcher(context, failed, TimeSpan.FromMinutes(2)).DispatchNextAsync(Token)
            );
        await using var fresh = Context(connection);
        var row = await fresh.Set<OutboxRow>().SingleAsync(Token);
        Assert.Null(row.DispatchedAt);
        Assert.Null(row.LeaseToken);
        Assert.True(row.AvailableAt > row.QueuedAt.AddMinutes(1));
        Assert.Equal(
            OutboxDispatchResult.NoWork,
            await Dispatcher(fresh, new()).DispatchNextAsync(Token)
        );
        await SqlAsync(
            connection,
            "UPDATE messages.pending SET available_at = clock_timestamp() - interval '1 second'"
        );
        Assert.Equal(
            OutboxDispatchResult.Published,
            await Dispatcher(fresh, new()).DispatchNextAsync(Token)
        );
    }

    [Fact]
    public async Task ExternalAcceptanceFollowedByCompletionFailureRepeatsTheRetainedEnvelopeInAFreshContext()
    {
        string connection = await DatabaseAsync(postgres);
        var message = await EnqueueAsync(connection);
        await SqlAsync(
            connection,
            "ALTER TABLE messages.pending ADD CONSTRAINT test_completion CHECK (dispatched_at IS NULL)"
        );
        var publisher = new RecordingPublisher();
        await using (var context = Context(connection))
        {
            var failure = await Assert.ThrowsAsync<OutboxCompletionException>(() =>
                Dispatcher(context, publisher).DispatchNextAsync(Token)
            );
            Assert.Equal(message.MessageId, failure.MessageId);
            Assert.Equal(
                PostgresErrorCodes.CheckViolation,
                Assert.IsType<PostgresException>(failure.InnerException).SqlState
            );
        }

        await SqlAsync(connection, "ALTER TABLE messages.pending DROP CONSTRAINT test_completion");
        await ExpireAsync(connection);
        await using var recovered = Context(connection);
        Assert.Equal(
            OutboxDispatchResult.Published,
            await Dispatcher(recovered, publisher).DispatchNextAsync(Token)
        );
        Assert.Equal(2, publisher.Messages.Count);
        Assert.All(publisher.Messages, delivered =>
        {
            Assert.Equal(message.MessageId, delivered.MessageId);
            Assert.True(JsonElement.DeepEquals(message.Payload, delivered.Payload));
        });
        Assert.Single(
            publisher.Messages.Select(delivered => delivered.Payload.GetRawText()).Distinct()
        );
    }

    [Fact]
    public async Task CancellationLeavesAnAbandonedClaimRecoverableAndDoesNotFalselyComplete()
    {
        string connection = await DatabaseAsync(postgres);
        await EnqueueAsync(connection);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var publisher = new RecordingPublisher
        {
            OnPublish = async (_, token) =>
            {
                entered.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            },
        };
        await using (var context = Context(connection))
        {
            var dispatch = Dispatcher(context, publisher).DispatchNextAsync(cancellation.Token);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dispatch);
        }
        await using var fresh = Context(connection);
        var abandoned = await fresh.Set<OutboxRow>().AsNoTracking().SingleAsync(Token);
        Assert.NotNull(abandoned.LeaseToken);
        Assert.Null(abandoned.DispatchedAt);
        await ExpireAsync(connection);
        Assert.Equal(
            OutboxDispatchResult.Published,
            await Dispatcher(fresh, new()).DispatchNextAsync(Token)
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationAfterThePublisherReturnsStillRecordsItsOutcome(bool fails)
    {
        string connection = await DatabaseAsync(postgres);
        var message = await EnqueueAsync(connection);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var publication = new IOException("publisher failed before shutdown");
        var publisher = new RecordingPublisher
        {
            OnPublish = async (_, _) =>
            {
                await cancellation.CancelAsync();
                if (fails)
                    throw publication;
            },
        };
        await using (var context = Context(connection))
        {
            var dispatch = Dispatcher(context, publisher, TimeSpan.FromMinutes(2))
                .DispatchNextAsync(cancellation.Token);
            Assert.Equal(
                fails ? OutboxDispatchResult.FailureRecorded : OutboxDispatchResult.Published,
                await dispatch
            );
        }

        var row = await OutboxRecoveryProof.ReadAsync(connection, message.MessageId);
        Assert.Null(row.LeaseToken);
        Assert.Equal(fails ? 1 : 0, row.FailureCount);
        Assert.Equal(!fails, row.DispatchedAt is not null);
        if (fails)
            Assert.True(row.AvailableAt > row.QueuedAt.AddMinutes(1));
    }

    // The dispatcher cancels a publisher at three quarters of the lease and records the
    // failure while the claim still holds, so no successor can claim the row before the charge.
    // The fake clock reaches the deadline at once, so lease_until is still ahead on the
    // database clock.
    [Fact]
    public async Task PublisherSlowerThanTheLeaseIsCancelledChargedAndNoLongerBlocksItsRoute()
    {
        string connection = await DatabaseAsync(postgres);
        var slow = await EnqueueAsync(connection);
        var later = await EnqueueAsync(connection);
        OutboxFailure? charged = null;
        DateTimeOffset? leaseUntil = null;
        var policy = new OutboxRecoveryProof.Policy(failure =>
        {
            charged = failure;
            return new OutboxFailureDecision.RetryAfter(TimeSpan.FromMinutes(5), "slow");
        });
        var clock = new FakeTimeProvider();
        var publisher = new RecordingPublisher
        {
            OnPublish = async (message, token) =>
            {
                if (message.MessageId != slow.MessageId)
                    return;
                leaseUntil = (
                    await OutboxRecoveryProof.ReadAsync(connection, slow.MessageId)
                ).LeaseUntil;
                clock.Advance(TimeSpan.FromSeconds(45));
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            },
        };
        await using var context = Context(connection);
        var dispatcher = RegisteredDispatcher.Create(
            context,
            publisher,
            new(TimeSpan.FromMinutes(1), TimeSpan.Zero),
            policy,
            timeProvider: clock
        );

        Assert.Equal(
            OutboxDispatchResult.FailureRecorded,
            await dispatcher.DispatchNextAsync(Token).WaitAsync(TimeSpan.FromSeconds(10), Token)
        );

        Assert.NotNull(charged);
        var timedOut = Assert.IsType<TimeoutException>(charged.Exception);
        Assert.IsAssignableFrom<OperationCanceledException>(timedOut.InnerException);
        Assert.Equal(slow.MessageId, charged.Message.MessageId);
        Assert.Equal(1, charged.FailureCount);
        var row = await OutboxRecoveryProof.ReadAsync(connection, slow.MessageId);
        Assert.Equal(1, row.FailureCount);
        Assert.Equal("slow", row.LastFailureCode);
        Assert.Null(row.LeaseToken);
        Assert.Null(row.DispatchedAt);
        Assert.NotNull(leaseUntil);
        Assert.True(
            row.LastFailedAt < leaseUntil,
            $"The failure was recorded at {row.LastFailedAt:O}, after the lease ended at {leaseUntil:O}."
        );
        Assert.Equal(OutboxDispatchResult.Published, await dispatcher.DispatchNextAsync(Token));
        Assert.Equal(
            [slow.MessageId, later.MessageId],
            publisher.Messages.Select(message => message.MessageId)
        );
    }

    [Fact]
    public async Task PublicationAndDeferFailuresAreBothRetained()
    {
        string connection = await DatabaseAsync(postgres);
        await EnqueueAsync(connection);
        var publication = new IOException("network failed");
        var publisher = new RecordingPublisher
        {
            OnPublish = async (_, _) =>
            {
                await SqlAsync(
                    connection,
                    "ALTER TABLE messages.pending ADD CONSTRAINT test_defer CHECK (lease_token IS NOT NULL)"
                );
                throw publication;
            },
        };
        await using var context = Context(connection);
        var failure = await Assert.ThrowsAsync<OutboxFailureAccountingException>(() =>
            Dispatcher(context, publisher).DispatchNextAsync(Token)
        );
        Assert.Same(publication, failure.InnerException);
        Assert.IsType<PostgresException>(failure.AccountingFailure);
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
