using System.Text.Json;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Gloaming.Messaging.OutboxPostgres.Tests.OutboxProof;
using static Gloaming.Messaging.OutboxPostgres.Tests.OutboxRecoveryProof;

namespace Gloaming.Messaging.OutboxPostgres.Tests;

public sealed class FailureRecoveryTests(PostgreSqlFixture postgres)
{
    [Fact]
    public async Task OutboxMessage_DeadLetteredByARetryBudgetThenRedriven_KeepsItsEnvelopeAndCounts()
    {
        string connection = await DatabaseAsync(postgres);
        var original = await EnqueueAsync(connection);
        var budget = new Policy(failure =>
            failure.FailuresSinceRedrive < 2
                ? new FailureDecision.RetryAfter(TimeSpan.Zero, "transient")
                : new FailureDecision.DeadLetter("budget")
        );
        await FailAsync(connection, budget);
        var first = await ReadAsync(connection, original.MessageId);
        Assert.Equal(1, first.Attempts);
        Assert.Equal(1, first.FailureCount);
        Assert.Equal(1, first.FailuresSinceRedrive);
        Assert.Equal(2, first.Revision);
        Assert.Null(first.LeaseToken);
        await FailAsync(connection, budget);
        var stopped = await ReadAsync(connection, original.MessageId);
        Assert.Equal(2, stopped.FailureCount);
        Assert.NotNull(stopped.DeadLetteredAt);
        await using (var fresh = Context(connection))
            Assert.Equal(
                OutboxDispatchResult.NoWork,
                await Dispatcher(fresh, new()).DispatchNextAsync(Token)
            );

        for (int cycle = 1; cycle <= 2; cycle++)
        {
            Assert.Equal(
                DeadLetterRedriveResult.Redriven,
                await StoreAsync(connection, store =>
                    store.RedriveAsync("exports", original.MessageId, stopped.Revision, Token)
                )
            );
            Assert.Equal(
                DeadLetterRedriveResult.NotApplied,
                await StoreAsync(connection, store =>
                    store.RedriveAsync("exports", original.MessageId, stopped.Revision, Token)
                )
            );
            var redriven = await ReadAsync(connection, original.MessageId);
            Assert.Equal(cycle, redriven.RedriveCount);
            Assert.Equal(0, redriven.FailuresSinceRedrive);
            Assert.Equal(stopped.FailureCount, redriven.FailureCount);
            Assert.Equal(stopped.LastFailedAt, redriven.LastFailedAt);
            if (cycle == 1)
            {
                await FailAsync(connection, Stop);
                var again = await ReadAsync(connection, original.MessageId);
                Assert.Equal(3, again.FailureCount);
                Assert.Equal(1, again.FailuresSinceRedrive);
                Assert.Equal(
                    DeadLetterRedriveResult.NotApplied,
                    await StoreAsync(connection, store =>
                        store.RedriveAsync("exports", original.MessageId, stopped.Revision, Token)
                    )
                );
                stopped = again;
            }
        }

        var publisher = new RecordingPublisher();
        await using (var fresh = Context(connection))
            Assert.Equal(
                OutboxDispatchResult.Published,
                await Dispatcher(fresh, publisher).DispatchNextAsync(Token)
            );
        var completed = await ReadAsync(connection, original.MessageId);
        Assert.Equal(4, completed.Attempts);
        Assert.Equal(3, completed.FailureCount);
        Assert.Equal(2, completed.RedriveCount);
        Assert.Equal(first.QueuedAt, completed.QueuedAt);
        Assert.NotNull(completed.DispatchedAt);
        Assert.Equal(
            DeadLetterRedriveResult.NotApplied,
            await StoreAsync(connection, store =>
                store.RedriveAsync("exports", original.MessageId, completed.Revision, Token)
            )
        );
        Assert.True(JsonElement.DeepEquals(original.Payload, completed.Payload));
        Assert.Equal(original.RouteKey, completed.RouteKey);
        Assert.Equal(original.MessageName, completed.MessageName);
        Assert.Equal(original.SchemaVersion, completed.SchemaVersion);
        Assert.Equal(original.TenantKey, completed.TenantKey);
        Assert.Equal(original.CorrelationId, completed.CorrelationId);
        Assert.Equal(original.CausationId, completed.CausationId);
        Assert.Equal(original.TraceParent, completed.TraceParent);
        Assert.Equal(original.TraceState, completed.TraceState);
        Assert.Equal(original.MessageId, Assert.Single(publisher.Messages).MessageId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ObsoletePublisher_AfterItsSuccessorsDeadLetterIsRedriven_CannotAlterTheMessage(
        bool oldFails
    )
    {
        string connection = await DatabaseAsync(postgres);
        var original = await EnqueueAsync(connection);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = new RecordingPublisher
        {
            OnPublish = async (_, token) =>
            {
                entered.SetResult();
                await release.Task.WaitAsync(token);
                accepted.SetResult();
                if (oldFails)
                    throw new IOException("late ambiguous acceptance");
            },
        };
        await using var oldContext = Context(connection);
        var oldAttempt = RegisteredDispatcher
            .Create(
                oldContext,
                old,
                new() { LeaseDuration = TimeSpan.FromSeconds(30), RetryDelay = TimeSpan.Zero },
                failurePolicy: Stop
            )
            .DispatchNextAsync(Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        try
        {
            await ExpireAsync(connection);
            await FailAsync(connection, Stop);
            var stopped = await ReadAsync(connection, original.MessageId);
            Assert.Equal(1, stopped.FailureCount);
            Assert.Equal(2, stopped.Attempts);
            Assert.Equal(
                DeadLetterRedriveResult.Redriven,
                await StoreAsync(connection, store =>
                    store.RedriveAsync("exports", original.MessageId, stopped.Revision, Token)
                )
            );
            var redriven = await ReadAsync(connection, original.MessageId);
            release.SetResult();
            Assert.Equal(OutboxDispatchResult.ClaimLost, await oldAttempt);
            Assert.True(accepted.Task.IsCompletedSuccessfully);
            var afterOld = await ReadAsync(connection, original.MessageId);
            Assert.Equal(redriven.Revision, afterOld.Revision);
            Assert.Equal(redriven.AvailableAt, afterOld.AvailableAt);
            Assert.Equal(redriven.FailureCount, afterOld.FailureCount);
            Assert.Equal(0, afterOld.FailuresSinceRedrive);
            Assert.Null(afterOld.DeadLetteredAt);
            Assert.Null(afterOld.LeaseToken);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OutboxDispatch_CommitResponseIsLost_KeepsTheCommittedOutcomeAndRecordsNothingMore(
        bool publicationFails
    )
    {
        string connection = await DatabaseAsync(postgres);
        var original = await EnqueueAsync(connection);
        var publisher = new RecordingPublisher
        {
            OnPublish = (_, _) =>
                publicationFails ? throw new IOException("publisher failed") : Task.CompletedTask,
        };
        await using var lostResponse = LostCommitProxy.Start(connection, 2);
        await using var database = Context(lostResponse.ConnectionString);
        var dispatcher = RegisteredDispatcher.Create(
            database,
            publisher,
            new() { LeaseDuration = TimeSpan.FromSeconds(30), RetryDelay = TimeSpan.Zero },
            failurePolicy: Stop
        );
        if (publicationFails)
        {
            var error = await Assert.ThrowsAsync<OutboxFailureAccountingException>(() =>
                dispatcher.DispatchNextAsync(Token)
            );
            Assert.Equal(original.MessageId, error.MessageId);
            Assert.IsType<IOException>(error.PublicationFailure);
            Assert.IsAssignableFrom<NpgsqlException>(error.AccountingFailure);
        }
        else
        {
            var error = await Assert.ThrowsAsync<OutboxCompletionException>(() =>
                dispatcher.DispatchNextAsync(Token)
            );
            Assert.Equal(original.MessageId, error.MessageId);
            Assert.IsAssignableFrom<NpgsqlException>(error.InnerException);
        }

        Assert.Equal(1, lostResponse.Dropped);
        var row = await ReadAsync(connection, original.MessageId);
        Assert.Equal(publicationFails ? 1 : 0, row.FailureCount);
        Assert.Equal(publicationFails, row.DeadLetteredAt is not null);
        Assert.Equal(!publicationFails, row.DispatchedAt is not null);
        Assert.Null(row.LeaseToken);
        await using var fresh = Context(connection);
        Assert.Equal(
            OutboxDispatchResult.NoWork,
            await Dispatcher(fresh, publisher).DispatchNextAsync(Token)
        );
        Assert.Single(publisher.Messages);
    }

    // The server committed the claim, so the message waits for the lease and is then published once.
    [Fact]
    public async Task OutboxDispatch_ClaimCommitResponseIsLost_PublishesNothingUntilTheLeaseExpires()
    {
        string connection = await DatabaseAsync(postgres);
        var original = await EnqueueAsync(connection);
        var publisher = new RecordingPublisher();
        await using var lostResponse = LostCommitProxy.Start(connection, 1);
        await using var database = Context(lostResponse.ConnectionString);

        var error = await Assert.ThrowsAsync<OutboxClaimNotConfirmedException>(() =>
            Dispatcher(database, publisher).DispatchNextAsync(Token)
        );

        Assert.Equal(original.MessageId, error.MessageId);
        Assert.IsAssignableFrom<NpgsqlException>(error.InnerException);
        Assert.Equal(1, lostResponse.Dropped);
        Assert.Empty(publisher.Messages);
        var row = await ReadAsync(connection, original.MessageId);
        Assert.Equal(1, row.Attempts);
        Assert.Equal(0, row.FailureCount);
        Assert.NotNull(row.LeaseToken);
        await using var fresh = Context(connection);
        var successor = Dispatcher(fresh, publisher);
        Assert.Equal(OutboxDispatchResult.NoWork, await successor.DispatchNextAsync(Token));
        await ExpireAsync(connection);
        Assert.Equal(OutboxDispatchResult.Published, await successor.DispatchNextAsync(Token));
        Assert.Equal(original.MessageId, Assert.Single(publisher.Messages).MessageId);
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    public async Task OutboxRetryDelay_AtZeroOrEitherSide_IsAdmittedOnlyIfNotNegative(
        long microseconds,
        bool admitted
    )
    {
        var delay = TimeSpan.FromMicroseconds(microseconds);
        // The configured default retry delay follows the same rule at registration.
        var registration = Record.Exception(() =>
            new ServiceCollection().AddPostgresOutboxDispatcher<OutboxConsumer, RecordingPublisher>(
                Table,
                new() { LeaseDuration = TimeSpan.FromSeconds(30), RetryDelay = delay }
            )
        );
        if (admitted)
            Assert.Null(registration);
        else
            Assert.IsType<ArgumentOutOfRangeException>(registration);

        string connection = await DatabaseAsync(postgres);
        var original = await EnqueueAsync(connection);
        var policy = new Policy(_ => new FailureDecision.RetryAfter(delay, "transient"));

        if (admitted)
        {
            await FailAsync(connection, policy);
            var retried = await ReadAsync(connection, original.MessageId);
            Assert.Equal(1, retried.FailureCount);
            Assert.Equal("transient", retried.LastFailureCode);
            Assert.Null(retried.DeadLetteredAt);
            Assert.Null(retried.LeaseToken);
        }
        else
        {
            await using var database = Context(connection);
            var publisher = new RecordingPublisher
            {
                OnPublish = (_, _) => throw new IOException("publication observation"),
            };
            var error = await Assert.ThrowsAsync<OutboxFailureAccountingException>(() =>
                RegisteredDispatcher
                    .Create(
                        database,
                        publisher,
                        new()
                        {
                            LeaseDuration = TimeSpan.FromSeconds(30),
                            RetryDelay = TimeSpan.Zero,
                        },
                        failurePolicy: policy
                    )
                    .DispatchNextAsync(Token)
            );
            Assert.IsType<InvalidOperationException>(error.AccountingFailure);
            var unchanged = await ReadAsync(connection, original.MessageId);
            Assert.Equal(0, unchanged.FailureCount);
            Assert.Null(unchanged.LastFailureCode);
            Assert.NotNull(unchanged.LeaseToken);
        }

        // A zero delay makes the message claimable again at once.
        if (delay == TimeSpan.Zero)
        {
            var publisher = new RecordingPublisher();
            await using var fresh = Context(connection);
            Assert.Equal(
                OutboxDispatchResult.Published,
                await Dispatcher(fresh, publisher).DispatchNextAsync(Token)
            );
            Assert.Equal(original.MessageId, Assert.Single(publisher.Messages).MessageId);
        }
    }

    [Fact]
    public async Task OutboxFailure_WhoseBackendDiesWhileRecording_KeepsBothErrorsAndAReclaimableClaim()
    {
        string connection = await DatabaseAsync(postgres);
        var message = await EnqueueAsync(connection);
        await using var barrier = new NpgsqlConnection(connection);
        await barrier.OpenAsync(Token);
        NpgsqlTransaction? locked = null;
        var publication = new IOException("publisher failed");
        var publisher = new RecordingPublisher
        {
            OnPublish = async (_, token) =>
            {
                locked = await barrier.BeginTransactionAsync(token);
                await using var command = new NpgsqlCommand(
                    "SELECT message_id FROM messages.pending FOR UPDATE",
                    barrier,
                    locked
                );
                await command.ExecuteScalarAsync(token);
                throw publication;
            },
        };
        string named = new NpgsqlConnectionStringBuilder(connection)
        {
            ApplicationName = "terminate-accounting",
        }.ConnectionString;
        await using var database = Context(named);
        var attempt = RegisteredDispatcher
            .Create(
                database,
                publisher,
                new() { LeaseDuration = TimeSpan.FromSeconds(30), RetryDelay = TimeSpan.Zero },
                failurePolicy: Stop
            )
            .DispatchNextAsync(Token);
        try
        {
            await PostgreSqlSessions.WaitForBlockedAsync(
                connection,
                applicationName: "terminate-accounting",
                cancellationToken: Token
            );
            Assert.True(
                await ScalarAsync(
                    connection,
                    "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = current_database() AND application_name = 'terminate-accounting'"
                )
            );
            var error = await Assert.ThrowsAsync<OutboxFailureAccountingException>(() => attempt);
            Assert.Same(publication, error.PublicationFailure);
            Assert.IsAssignableFrom<NpgsqlException>(error.AccountingFailure);
        }
        finally
        {
            if (locked is not null)
                await locked.DisposeAsync();
        }

        var row = await ReadAsync(connection, message.MessageId);
        Assert.Equal(0, row.FailureCount);
        Assert.NotNull(row.LeaseToken);
        await ExpireAsync(connection);
        await using var successor = Context(connection);
        Assert.Equal(
            OutboxDispatchResult.Published,
            await Dispatcher(successor, new()).DispatchNextAsync(Token)
        );
    }
}
