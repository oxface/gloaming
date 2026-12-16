using System.Data;
using System.Transactions;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.EntityFrameworkCore.Postgres;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using static Gloaming.Messaging.OutboxPostgres.IntegrationTests.OutboxProof;
using IsolationLevel = System.Data.IsolationLevel;

namespace Gloaming.Messaging.OutboxPostgres.IntegrationTests;

// Enqueue inserts at once on the caller's transaction, which the caller commits or rolls back with
// its business writes.
public sealed class ProducerTests(PostgreSqlFixture postgres)
{
    [Theory]
    [InlineData(IsolationLevel.ReadCommitted)]
    [InlineData(IsolationLevel.RepeatableRead)]
    [InlineData(IsolationLevel.Serializable)]
    public async Task BusinessAndOutgoingWorkCommitOrRollbackInTheRequestedNativeIsolation(
        IsolationLevel isolation
    )
    {
        string connection = await DatabaseAsync(postgres);
        Guid id = Guid.NewGuid();
        await using (var writer = Context(connection))
        {
            await using var transaction = await writer.Database.BeginTransactionAsync(
                isolation,
                Token
            );
            writer.Add(
                new BusinessState
                {
                    Id = id,
                    Version = 1,
                    Amount = 9,
                }
            );
            await new PostgresOutbox<OutboxConsumer>(writer).EnqueueAsync(
                transaction.GetDbTransaction(),
                Message(),
                Token
            );
            await writer.SaveChangesAsync(Token);
            await using var observer = Context(connection);
            Assert.Empty(await observer.Set<BusinessState>().ToArrayAsync(Token));
            Assert.Empty(await observer.Set<OutboxMessageRecord>().ToArrayAsync(Token));
            Assert.Equal(isolation, transaction.GetDbTransaction().IsolationLevel);
            await transaction.CommitAsync(Token);
        }
        await using (var writer = Context(connection))
        {
            await using var transaction = await writer.Database.BeginTransactionAsync(
                isolation,
                Token
            );
            writer.Add(
                new BusinessState
                {
                    Id = Guid.NewGuid(),
                    Version = 1,
                    Amount = 10,
                }
            );
            await new PostgresOutbox<OutboxConsumer>(writer).EnqueueAsync(
                transaction.GetDbTransaction(),
                Message(),
                Token
            );
            await writer.SaveChangesAsync(Token);
            await transaction.RollbackAsync(Token);
        }
        await using var fresh = Context(connection);
        Assert.Equal(id, Assert.Single(await fresh.Set<BusinessState>().ToArrayAsync(Token)).Id);
        var outgoing = Assert.Single(await fresh.Set<OutboxMessageRecord>().ToArrayAsync(Token));
        Assert.Equal("résumé", outgoing.Payload.GetProperty("name").GetString());
        Assert.Equal("tenant-alpha", outgoing.TenantKey);
        Assert.Equal("conversation", outgoing.CorrelationId);
        Assert.Equal("cause", outgoing.CausationId);
        Assert.Equal(0, outgoing.Attempts);
        Assert.NotEqual(default, outgoing.QueuedAt);
        Assert.NotEqual(default, outgoing.AvailableAt);
    }

    [Fact]
    public async Task ACallerOwnedNativeTransactionCommitsTheMessageWithoutTheContext()
    {
        string connection = await DatabaseAsync(postgres);
        await using var mapping = Context(connection);
        var outbox = new PostgresOutbox<OutboxConsumer>(mapping);
        await using var native = new NpgsqlConnection(connection);
        await native.OpenAsync(Token);
        await using (var transaction = await native.BeginTransactionAsync(Token))
        {
            await outbox.EnqueueAsync(transaction, Message(), Token);
            await transaction.RollbackAsync(Token);
        }
        await using (var transaction = await native.BeginTransactionAsync(Token))
        {
            await outbox.EnqueueAsync(transaction, Message(), Token);
            await transaction.CommitAsync(Token);
        }

        await using var fresh = Context(connection);
        Assert.Single(await fresh.Set<OutboxMessageRecord>().ToArrayAsync(Token));
        Assert.Equal(ConnectionState.Closed, mapping.Database.GetDbConnection().State);
    }

    [Fact]
    public async Task EnqueueRefusesAnEndedOrAmbientTransaction()
    {
        string connection = await DatabaseAsync(postgres);
        await using var writer = Context(connection);
        var outbox = new PostgresOutbox<OutboxConsumer>(writer);
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            outbox.EnqueueAsync(null!, Message(), Token)
        );

        var ended = await writer.Database.BeginTransactionAsync(Token);
        var native = ended.GetDbTransaction();
        await ended.CommitAsync(Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            outbox.EnqueueAsync(native, Message(), Token)
        );
        await ended.DisposeAsync();

        await using (var transaction = await writer.Database.BeginTransactionAsync(Token))
        {
            using var ambient = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                outbox.EnqueueAsync(transaction.GetDbTransaction(), Message(), Token)
            );
            Assert.Equal(
                "Enqueue requires the caller's open transaction without an ambient transaction.",
                refused.Message
            );
        }

        await using var fresh = Context(connection);
        Assert.Empty(await fresh.Set<OutboxMessageRecord>().ToArrayAsync(Token));
    }

    [Fact]
    public async Task ADuplicateMessageFailsAtEnqueueAndTheCallerRollsBackItsBusinessSave()
    {
        string connection = await DatabaseAsync(postgres);
        Guid id = Guid.NewGuid();
        var original = await EnqueueAsync(connection);
        await using (var writer = Context(connection))
        {
            await using var transaction = await writer.Database.BeginTransactionAsync(Token);
            writer.Add(
                new BusinessState
                {
                    Id = id,
                    Amount = 4,
                    Version = 1,
                }
            );
            await writer.SaveChangesAsync(Token);
            var failure = await Assert.ThrowsAsync<PostgresException>(() =>
                new PostgresOutbox<OutboxConsumer>(writer).EnqueueAsync(
                    transaction.GetDbTransaction(),
                    Message(original.MessageId),
                    Token
                )
            );
            Assert.Equal(PostgresErrorCodes.UniqueViolation, failure.SqlState);
            await transaction.RollbackAsync(Token);
        }

        await using var fresh = Context(connection);
        Assert.Empty(await fresh.Set<BusinessState>().ToArrayAsync(Token));
        Assert.Single(await fresh.Set<OutboxMessageRecord>().ToArrayAsync(Token));
    }

    // The message is written before the business save, so a caller that commits only after every
    // write succeeded never commits the losing decision's message.
    [Theory]
    [InlineData(IsolationLevel.ReadCommitted)]
    [InlineData(IsolationLevel.Serializable)]
    public async Task CompetingBusinessDecisionsCannotCommitTheirLosingOutgoingWork(
        IsolationLevel isolation
    )
    {
        string connection = await DatabaseAsync(postgres);
        Guid id = Guid.NewGuid();
        await using (var setup = Context(connection))
        {
            setup.Add(
                new BusinessState
                {
                    Id = id,
                    Amount = 2,
                    Version = 1,
                }
            );
            await setup.SaveChangesAsync(Token);
        }
        await using var winner = Context(connection);
        await using var loser = Context(connection);
        await using var first = await winner.Database.BeginTransactionAsync(isolation, Token);
        await using var second = await loser.Database.BeginTransactionAsync(isolation, Token);
        var winningState = await winner.Set<BusinessState>().SingleAsync(Token);
        var losingState = await loser.Set<BusinessState>().SingleAsync(Token);
        winningState.Amount = 1;
        losingState.Amount = 0;
        winningState.Version++;
        losingState.Version++;
        await new PostgresOutbox<OutboxConsumer>(winner).EnqueueAsync(
            first.GetDbTransaction(),
            Message(),
            Token
        );
        await new PostgresOutbox<OutboxConsumer>(loser).EnqueueAsync(
            second.GetDbTransaction(),
            Message(),
            Token
        );
        await winner.SaveChangesAsync(Token);
        await first.CommitAsync(Token);
        var conflict = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
            loser.SaveChangesAsync(Token)
        );
        if (isolation == IsolationLevel.Serializable)
            Assert.Equal(
                PostgresErrorCodes.SerializationFailure,
                Assert.IsType<PostgresException>(conflict.InnerException).SqlState
            );

        await second.RollbackAsync(Token);
        await using var fresh = Context(connection);
        Assert.Equal(1, (await fresh.Set<BusinessState>().SingleAsync(Token)).Amount);
        Assert.Single(await fresh.Set<OutboxMessageRecord>().ToArrayAsync(Token));
    }
}
