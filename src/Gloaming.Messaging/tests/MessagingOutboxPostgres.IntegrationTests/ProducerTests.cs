using System.Transactions;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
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
    public async Task BusinessWriteAndMessage_AtARequestedIsolationLevel_CommitOrRollBackTogether(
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
            await new PostgresOutbox<OutboxConsumer>(Table).EnqueueAsync(
                transaction.GetDbTransaction(),
                Message(),
                Token
            );
            await writer.SaveChangesAsync(Token);
            await using var observer = Context(connection);
            Assert.Empty(await observer.Set<BusinessState>().ToArrayAsync(Token));
            Assert.Empty(await observer.Set<OutboxRow>().ToArrayAsync(Token));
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
            await new PostgresOutbox<OutboxConsumer>(Table).EnqueueAsync(
                transaction.GetDbTransaction(),
                Message(),
                Token
            );
            await writer.SaveChangesAsync(Token);
            await transaction.RollbackAsync(Token);
        }
        await using var fresh = Context(connection);
        Assert.Equal(id, Assert.Single(await fresh.Set<BusinessState>().ToArrayAsync(Token)).Id);
        var outgoing = Assert.Single(await fresh.Set<OutboxRow>().ToArrayAsync(Token));
        Assert.Equal("résumé", outgoing.Payload.GetProperty("name").GetString());
        Assert.Equal("tenant-alpha", outgoing.TenantKey);
        Assert.Equal("conversation", outgoing.CorrelationId);
        Assert.Equal("cause", outgoing.CausationId);
        Assert.Equal(0, outgoing.Attempts);
        Assert.NotEqual(default, outgoing.QueuedAt);
        Assert.NotEqual(default, outgoing.AvailableAt);
    }

    [Fact]
    public async Task Enqueue_UnderTenantRowSecurityWithOnlyAnInsertGrant_IsStoredForItsTenantAndDeniedForAnother()
    {
        string connection = await DatabaseAsync(postgres);
        string role = "producer_" + Guid.NewGuid().ToString("N");
        await SqlAsync(
            connection,
            $"""
            CREATE ROLE "{role}" LOGIN PASSWORD 'producer-proof' NOSUPERUSER NOBYPASSRLS;
            GRANT USAGE ON SCHEMA messages TO "{role}";
            GRANT INSERT ON messages.pending TO "{role}";
            ALTER TABLE messages.pending ENABLE ROW LEVEL SECURITY;
            CREATE POLICY tenant ON messages.pending USING (tenant_key = 'tenant-alpha');
            """
        );
        string restricted = new NpgsqlConnectionStringBuilder(connection)
        {
            Username = role,
            Password = "producer-proof",
        }.ConnectionString;

        var own = await EnqueueAsync(restricted);
        var denied = await Assert.ThrowsAsync<PostgresException>(() =>
            EnqueueAsync(
                restricted,
                new(Guid.NewGuid(), "exports", "render", 1, Message().Payload, "tenant-beta")
            )
        );

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
        await using var owner = Context(connection);
        Assert.Equal(
            own.MessageId,
            (await owner.Set<OutboxRow>().AsNoTracking().SingleAsync(Token)).MessageId
        );
    }

    [Fact]
    public async Task Enqueue_OnAPlainNpgsqlTransaction_IsKeptOnlyIfCommitted()
    {
        string connection = await DatabaseAsync(postgres);
        var outbox = new PostgresOutbox<OutboxConsumer>(Table);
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
        Assert.Single(await fresh.Set<OutboxRow>().ToArrayAsync(Token));
    }

    [Fact]
    public Task Enqueue_WithoutATransaction_IsRejected() =>
        Assert.ThrowsAsync<ArgumentNullException>("transaction", () =>
            new PostgresOutbox<OutboxConsumer>(Table).EnqueueAsync(null!, Message(), Token)
        );

    [Fact]
    public async Task Enqueue_WithAnEndedOrAmbientTransaction_IsRejected()
    {
        string connection = await DatabaseAsync(postgres);
        await using var writer = Context(connection);
        var outbox = new PostgresOutbox<OutboxConsumer>(Table);
        var ended = await writer.Database.BeginTransactionAsync(Token);
        var native = ended.GetDbTransaction();
        await ended.CommitAsync(Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            outbox.EnqueueAsync(native, Message(), Token)
        );
        await ended.DisposeAsync();

        var admitted = Message();
        await using (var transaction = await writer.Database.BeginTransactionAsync(Token))
        {
            using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    outbox.EnqueueAsync(transaction.GetDbTransaction(), Message(), Token)
                );

            // Without the ambient transaction, the same transaction takes the message.
            await outbox.EnqueueAsync(transaction.GetDbTransaction(), admitted, Token);
            await transaction.CommitAsync(Token);
        }

        await using var fresh = Context(connection);
        Assert.Equal(
            admitted.MessageId,
            Assert.Single(await fresh.Set<OutboxRow>().ToArrayAsync(Token)).MessageId
        );
    }

    [Fact]
    public async Task DuplicateMessageId_OnEnqueue_FailsAtTheDatabaseAndTheCallerCanRollBack()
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
                new PostgresOutbox<OutboxConsumer>(Table).EnqueueAsync(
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
        Assert.Single(await fresh.Set<OutboxRow>().ToArrayAsync(Token));
    }
}
