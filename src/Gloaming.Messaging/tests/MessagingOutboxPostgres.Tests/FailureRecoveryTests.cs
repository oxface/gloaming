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
            var unconfirmed = await Assert.ThrowsAsync<OutboxOutcomeNotConfirmedException>(() =>
                dispatcher.DispatchOneAsync(Token)
            );
            var error = Assert.Single(unconfirmed.AccountingFailures);
            Assert.Equal(original.MessageId, error.MessageId);
            Assert.IsType<IOException>(error.PublicationFailure);
            Assert.IsAssignableFrom<NpgsqlException>(error.AccountingFailure);
        }
        else
        {
            var unconfirmed = await Assert.ThrowsAsync<OutboxOutcomeNotConfirmedException>(() =>
                dispatcher.DispatchOneAsync(Token)
            );
            var error = Assert.Single(unconfirmed.CompletionFailures);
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
            new OutboxDispatchResult(0, 0, 0),
            await Dispatcher(fresh, publisher).DispatchOneAsync(Token)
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
            Dispatcher(database, publisher).DispatchOneAsync(Token)
        );

        Assert.Equal([original.MessageId], error.MessageIds);
        Assert.IsAssignableFrom<NpgsqlException>(error.InnerException);
        Assert.Equal(1, lostResponse.Dropped);
        Assert.Empty(publisher.Messages);
        var row = await ReadAsync(connection, original.MessageId);
        Assert.Equal(1, row.Attempts);
        Assert.Equal(0, row.FailureCount);
        Assert.NotNull(row.LeaseToken);
        await using var fresh = Context(connection);
        var successor = Dispatcher(fresh, publisher);
        Assert.Equal(new OutboxDispatchResult(0, 0, 0), await successor.DispatchOneAsync(Token));
        await ExpireAsync(connection);
        Assert.Equal(new OutboxDispatchResult(1, 0, 0), await successor.DispatchOneAsync(Token));
        Assert.Equal(original.MessageId, Assert.Single(publisher.Messages).MessageId);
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
            .DispatchOneAsync(Token);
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
            var unconfirmed = await Assert.ThrowsAsync<OutboxOutcomeNotConfirmedException>(() =>
                attempt
            );
            var error = Assert.Single(unconfirmed.AccountingFailures);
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
            new OutboxDispatchResult(1, 0, 0),
            await Dispatcher(successor, new()).DispatchOneAsync(Token)
        );
    }
}
