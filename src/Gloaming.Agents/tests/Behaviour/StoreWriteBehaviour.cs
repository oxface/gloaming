using System.Text.Json;
using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Conversations.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.Agents.AI;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.AI;

namespace Gloaming.Agents.Behaviour;

// A store call saves its own row through a context of its own, and leaves the consumer's context
// and its pending changes to the consumer.
public abstract class StoreWriteBehaviour(TestDatabase provider) : PersistenceProof(provider)
{
    // The transcript requires the caller's transaction, so it has no case without one.
    public static TheoryData<string, bool> StoreCalls =>
        new()
        {
            { "history", false },
            { "history", true },
            { "checkpoint", false },
            { "checkpoint", true },
            { "entry", true },
        };

    [Theory]
    [MemberData(nameof(StoreCalls))]
    public async Task StoreCall_WithAnUnrelatedPendingEntity_SavesOnlyItsOwnRow(
        string record,
        bool inTransaction
    )
    {
        await using var database = Open(await DatabaseAsync());
        await using var transaction = await BeginAsync(database, inTransaction);
        var head = new DocumentHead();
        database.Add(head);

        await StoreAsync(database, database.Contexts, record);

        // Read on the consumer's connection and transaction, where a written row is visible.
        Assert.Equal(1, await CountAsync(database, record));
        Assert.Equal(EntityState.Added, database.Entry(head).State);
        Assert.Equal(0, await database.Set<DocumentHead>().AsNoTracking().CountAsync(Token));
    }

    [Theory]
    [MemberData(nameof(StoreCalls))]
    public async Task StoreCall_RepeatedAfterAFailedWrite_StoresOneRowAndTracksNothing(
        string record,
        bool inTransaction
    )
    {
        string table = record switch
        {
            "history" => "agent_history",
            "checkpoint" => "agent_checkpoints",
            _ => "conversation_entries",
        };
        await using var database = Open(await DatabaseAsync());
        await database.Database.ExecuteSqlRawAsync(
            Provider.RejectInsertsSql("documents", table, "rejected"),
            Token
        );
        await using var transaction = await BeginAsync(database, inTransaction);

        await Assert.ThrowsAsync<DbUpdateException>(() =>
            StoreAsync(database, database.Contexts, record)
        );

        Assert.Empty(database.ChangeTracker.Entries());
        await database.Database.ExecuteSqlRawAsync(
            Provider.AllowInsertsSql("documents", table, "rejected"),
            Token
        );
        await StoreAsync(database, database.Contexts, record);
        Assert.Empty(database.ChangeTracker.Entries());
        Assert.Equal(1, await CountAsync(database, record));
    }

    [Theory]
    [InlineData("history")]
    [InlineData("checkpoint")]
    [InlineData("entry")]
    public async Task StoreCall_WithAFactoryOfAnotherPartition_IsRejectedAndStoresNoRow(
        string record
    )
    {
        var connection = await DatabaseAsync();
        await using var database = Open(connection);
        await using var foreign = Open(connection, "foreign");
        await using var transaction = await database.Database.BeginTransactionAsync(Token);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            StoreAsync(database, foreign.Contexts, record)
        );

        Assert.Equal(0, await CountAsync(database, record));
    }

    // A write puts the caller's connection on the store's context, and a pool would hand that
    // context, with the connection, to its next user.
    [Theory]
    [InlineData("history")]
    [InlineData("checkpoint")]
    [InlineData("entry")]
    public async Task StoreCall_WithAPooledFactory_IsRejectedAndStoresNoRow(string record)
    {
        string connection = await Provider.CreateDatabaseAsync(Token);
        var pool = new PooledDbContextFactory<PooledContext>(
            Provider.Use(new DbContextOptionsBuilder<PooledContext>(), connection).Options
        );
        await using var database = await pool.CreateDbContextAsync(Token);
        await database.Database.EnsureCreatedAsync(Token);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            StoreAsync(database, pool, record)
        );

        Assert.Equal(0, await CountAsync(database, record));
        await using var next = await pool.CreateDbContextAsync(Token);
        Assert.NotSame(database.Database.GetDbConnection(), next.Database.GetDbConnection());
    }

    private static async Task<IDbContextTransaction?> BeginAsync(
        DemoContext database,
        bool inTransaction
    ) => inTransaction ? await database.Database.BeginTransactionAsync(Token) : null;

    // Calls the record's store once, without a model call.
    private static async Task StoreAsync<TContext>(
        TContext database,
        IDbContextFactory<TContext> contexts,
        string record
    )
        where TContext : DbContext
    {
        var payload = JsonSerializer.SerializeToElement("value");
        switch (record)
        {
            case "history":
                var agent = new ChatClientAgent(new RecordingClient());
                var session = await agent.CreateSessionAsync(Token);
#pragma warning disable MAAI001 // Native successful-invocation hook stores one snapshot directly.
                await new EfChatHistoryProvider<TContext>(
                    database,
                    contexts,
                    "demo",
                    "document",
                    "editor"
                ).InvokedAsync(
                    new(
                        agent,
                        session,
                        [new(ChatRole.User, "request")],
                        [new(ChatRole.Assistant, "response")]
                    ),
                    Token
                );
#pragma warning restore MAAI001
                break;
            case "checkpoint":
                await new EfCheckpointStore<TContext>(
                    database,
                    contexts,
                    "demo",
                    "document",
                    cancellationToken: Token
                ).CreateCheckpointAsync("session", payload);
                break;
            default:
                await new EfConversationTranscript<TContext>(
                    database,
                    contexts,
                    "demo",
                    "document"
                ).AppendAsync(Guid.NewGuid(), "message", 1, payload, DateTimeOffset.UtcNow, Token);
                break;
        }
    }
}
