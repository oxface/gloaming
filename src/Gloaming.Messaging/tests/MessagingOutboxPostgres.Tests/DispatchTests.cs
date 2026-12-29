using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Npgsql;
using static Gloaming.Messaging.OutboxPostgres.Tests.OutboxProof;
using static Gloaming.Messaging.OutboxPostgres.Tests.OutboxRecoveryProof;

namespace Gloaming.Messaging.OutboxPostgres.Tests;

public sealed class DispatchTests(PostgreSqlFixture postgres)
{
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
                new OutboxDispatchResult(1, 0, 0),
                await Dispatcher(database, publisher).DispatchOneAsync(Token)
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
            new OutboxDispatchResult(0, 0, 0),
            await Dispatcher(context, publisher)
                .DispatchOneAsync(Token)
                .WaitAsync(Limits.WithoutWaiting, Token)
        );
        Assert.Empty(publisher.Messages);
        await locked.RollbackAsync(Token);
        Assert.Equal(
            new OutboxDispatchResult(1, 0, 0),
            await Dispatcher(context, publisher).DispatchOneAsync(Token)
        );
    }
}
