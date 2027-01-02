using System.Data.Common;
using System.Text.Json;
using System.Transactions;
using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Conversations.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.AI;

namespace Gloaming.Agents.Behaviour;

// What the stores do without the caller's transaction, in one that ended underneath EF, which keeps
// it as the context's current one, and in one that EF doesn't know. A read may run without a
// transaction, but not outside the one that the caller believes it is in.
public abstract class StoreTransactionBehaviour(TestDatabase provider) : PersistenceProof(provider)
{
    [Fact]
    public async Task TranscriptAppend_WithoutATransaction_IsRejectedAndStoresNoEntry()
    {
        await using var database = Open(await DatabaseAsync());
        var payload = JsonSerializer.SerializeToElement("value");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Transcript(database)
                .AppendAsync(Guid.NewGuid(), "message", 1, payload, DateTimeOffset.UtcNow, Token)
        );
        Assert.Empty(await database.Set<ConversationEntry>().ToArrayAsync(Token));
    }

    // An ambient transaction would not undo the removal when it rolls back. EF only warns of one on
    // SQLite, and with the warning ignored the removal alone refuses it there.
    [Theory]
    [InlineData("transcript removal", false)]
    [InlineData("transcript removal", true)]
    [InlineData("history removal", false)]
    [InlineData("history removal", true)]
    [InlineData("checkpoint removal", false)]
    [InlineData("checkpoint removal", true)]
    public async Task Removal_WithoutATransactionOrBesideAnAmbientOne_IsRejectedBeforeAnyCommand(
        string removal,
        bool besideAnAmbientOne
    )
    {
        var commands = new CommandCount();
        var connection = await DatabaseAsync();
        await using var database = new DemoContext(
            DemoContext.Options(
                options =>
                    Provider
                        .Use(options, connection)
                        .ReplaceService<IModelCustomizer, ConversationHeadsModel>()
                        .ConfigureWarnings(x =>
                            x.Ignore(RelationalEventId.AmbientTransactionWarning)
                        ),
                commands
            )
        );
        await using var transaction = besideAnAmbientOne
            ? await database.Database.BeginTransactionAsync(Token)
            : null;
        using var ambient = besideAnAmbientOne
            ? new TransactionScope(TransactionScopeAsyncFlowOption.Enabled)
            : null;
        var remove = await StoreCallAsync(database, removal);
        commands.Started = 0;

        await Assert.ThrowsAsync<InvalidOperationException>(remove);

        Assert.Equal(0, commands.Started);
    }

    [Fact]
    public async Task AgentStoreWrites_WithoutATransactionOnADedicatedContext_AreCommitted()
    {
        var connection = await DatabaseAsync();
        var payload = JsonSerializer.SerializeToElement(new { state = "checkpointed" });
        var agent = new ChatClientAgent(new RecordingClient());
        var session = await agent.CreateSessionAsync(Token);
        CheckpointInfo checkpoint;
        await using (var stores = Open(connection))
        {
            var checkpoints = new EfCheckpointStore<DemoContext>(
                stores,
                stores.Contexts,
                "demo",
                "document",
                cancellationToken: Token
            );
            checkpoint = await checkpoints.CreateCheckpointAsync("session", payload);
            // The parent check and the next sequence read the first checkpoint back at once.
            await checkpoints.CreateCheckpointAsync("session", payload, checkpoint);
#pragma warning disable MAAI001 // Native successful-invocation hook stores one snapshot directly.
            await new EfChatHistoryProvider<DemoContext>(
                stores,
                stores.Contexts,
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
            Assert.Null(stores.Database.CurrentTransaction);
        }

        await using var fresh = Open(connection);
        var restored = await new EfCheckpointStore<DemoContext>(
            fresh,
            fresh.Contexts,
            "demo",
            "document",
            cancellationToken: Token
        ).RetrieveCheckpointAsync("session", checkpoint);
        Assert.Equal(payload.GetRawText(), restored.GetRawText());
#pragma warning disable MAAI001 // Native loading hook restores the committed snapshot.
        var messages = await new EfChatHistoryProvider<DemoContext>(
            fresh,
            fresh.Contexts,
            "demo",
            "document",
            "editor"
        ).InvokingAsync(new(agent, session, []), Token);
#pragma warning restore MAAI001
        Assert.Equal(["request", "response"], messages.Select(x => x.Text));
    }

    [Theory]
    [InlineData("history")]
    [InlineData("checkpoint")]
    [InlineData("entry")]
    [InlineData("transcript removal")]
    [InlineData("history removal")]
    [InlineData("checkpoint removal")]
    public async Task StoreCall_AfterTheTransactionEndedUnderneathEf_IsRejectedBeforeAnyCommand(
        string record
    )
    {
        var commands = new CommandCount();
        var connection = await DatabaseAsync();
        // A transcript removal requires the heads.
        await using var database =
            record == "transcript removal"
                ? OpenWithHeads(connection, commands)
                : new DemoContext(Options(connection, commands));
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        // The first call gives the history a snapshot, which the second one reads.
        var store = await StoreCallAsync(database, record);
        await store();
        await transaction.GetDbTransaction().CommitAsync(Token);
        commands.Started = 0;

        await Assert.ThrowsAsync<InvalidOperationException>(store);

        Assert.Equal(0, commands.Started);
    }

    [Theory]
    [InlineData("history")]
    [InlineData("checkpoint")]
    [InlineData("checkpoints")]
    [InlineData("transcript")]
    [InlineData("transcript backwards")]
    [InlineData("whole transcript")]
    public async Task StoreRead_AfterTheTransactionEndedUnderneathEf_IsRejectedBeforeAnyCommand(
        string read
    )
    {
        var commands = new CommandCount();
        await using var database = new DemoContext(Options(await DatabaseAsync(), commands));
        var store = await StoreReadAsync(database, read);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        Assert.Equal(1, await store());
        await transaction.GetDbTransaction().CommitAsync(Token);
        commands.Started = 0;

        await Assert.ThrowsAsync<InvalidOperationException>(store);

        Assert.Equal(0, commands.Started);
    }

    // Each page is a read of its own, so the check of the first one says nothing about the next.
    [Fact]
    public async Task WholeTranscript_WithTheTransactionEndedUnderneathEfBetweenPages_IsRejectedBeforeAnyCommand()
    {
        var commands = new CommandCount();
        await using var database = new DemoContext(Options(await DatabaseAsync(), commands));
        await (await StoreReadAsync(database, "whole transcript"))();
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await using var entries = Transcript(database)
            .ReadAllAsync(Token)
            .GetAsyncEnumerator(Token);
        Assert.True(await entries.MoveNextAsync());
        await transaction.GetDbTransaction().CommitAsync(Token);
        commands.Started = 0;

        await Assert.ThrowsAsync<InvalidOperationException>(() => entries.MoveNextAsync().AsTask());

        Assert.Equal(0, commands.Started);
    }

    // The agent then stops before it calls the model, although this read needs no query.
    [Fact]
    public async Task HistoryRead_ForASessionWithoutASnapshotAfterTheTransactionEndedUnderneathEf_IsRejected()
    {
        await using var database = new DemoContext(Options(await DatabaseAsync()));
        var agent = new ChatClientAgent(new RecordingClient());
        var session = await agent.CreateSessionAsync(Token);
        var history = History(database);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        Assert.Empty(await ReadAsync());
        await transaction.GetDbTransaction().CommitAsync(Token);

        await Assert.ThrowsAsync<InvalidOperationException>(ReadAsync);

#pragma warning disable MAAI001 // The native hook reads the history directly.
        async Task<IEnumerable<ChatMessage>> ReadAsync() =>
            await history.InvokingAsync(new(agent, session, []), Token);
#pragma warning restore MAAI001
    }

    // A transaction that the caller began with SQL text. Without a current transaction these stores
    // write through EF's save, which begins none for a single row. One that it began would nest
    // inside the caller's where the driver doesn't refuse it.
    [Theory]
    [InlineData("history")]
    [InlineData("checkpoint")]
    public async Task StoreWrite_InsideATransactionBegunAsText_BeginsNoneAndRollsBackWithTheCallerTransaction(
        string record
    )
    {
        var transactions = new TransactionCount();
        await using var database = new DemoContext(Options(await DatabaseAsync(), transactions));
        await database.Database.OpenConnectionAsync(Token);
        var store = await StoreCallAsync(database, record);

        await database.Database.ExecuteSqlRawAsync("BEGIN TRANSACTION", Token);
        await store();
        Assert.Equal(1, await RowsAsync());
        await database.Database.ExecuteSqlRawAsync("ROLLBACK", Token);

        Assert.Equal(0, await RowsAsync());
        Assert.Equal(0, transactions.Started);

        async Task<int> RowsAsync() =>
            await database.Set<AgentHistorySnapshot>().CountAsync(Token)
            + await database.Set<AgentCheckpoint>().CountAsync(Token);
    }

    // Stores one record without a transaction and returns a read of it, which counts what it found.
    private static async Task<Func<Task<int>>> StoreReadAsync(DemoContext database, string read)
    {
        var payload = JsonSerializer.SerializeToElement("value");
        if (read is "checkpoint" or "checkpoints")
        {
            var checkpoints = new EfCheckpointStore<DemoContext>(
                database,
                database.Contexts,
                "demo",
                "document",
                cancellationToken: Token
            );
            var key = await checkpoints.CreateCheckpointAsync("session", payload);
            return read == "checkpoint"
                ? async () =>
                    (await checkpoints.RetrieveCheckpointAsync("session", key)).GetString()
                    == "value"
                        ? 1
                        : 0
                : async () => (await checkpoints.RetrieveIndexAsync("session")).Count();
        }

        if (read is "transcript" or "transcript backwards" or "whole transcript")
        {
            var transcript = new EfConversationTranscript<DemoContext>(
                database,
                database.Contexts,
                "demo",
                "document"
            );
            await using var writing = await database.Database.BeginTransactionAsync(Token);
            await transcript.AppendAsync(
                Guid.NewGuid(),
                "message",
                1,
                payload,
                DateTimeOffset.UtcNow,
                Token
            );
            await writing.CommitAsync(Token);
            return read switch
            {
                "transcript" => async () =>
                    (await transcript.ReadAsync(cancellationToken: Token)).Count,
                "transcript backwards" => async () =>
                    (await transcript.ReadBeforeAsync(cancellationToken: Token)).Count,
                _ => async () => await transcript.ReadAllAsync(Token).CountAsync(Token),
            };
        }

        var agent = new ChatClientAgent(new RecordingClient());
        var session = await agent.CreateSessionAsync(Token);
        var history = History(database);
#pragma warning disable MAAI001 // The native hooks write and read one snapshot directly.
        await history.InvokedAsync(new(agent, session, [new(ChatRole.User, "request")], []), Token);
        return async () => (await history.InvokingAsync(new(agent, session, []), Token)).Count();
#pragma warning restore MAAI001
    }

    // One store's call, which can be repeated in one agent session.
    private static async Task<Func<Task>> StoreCallAsync(DemoContext database, string record)
    {
        if (record.EndsWith("removal", StringComparison.Ordinal))
            return () => RemovalAsync(database, record);

        var payload = JsonSerializer.SerializeToElement("value");
        if (record == "checkpoint")
        {
            var checkpoints = new EfCheckpointStore<DemoContext>(
                database,
                database.Contexts,
                "demo",
                "document",
                cancellationToken: Token
            );
            return () => checkpoints.CreateCheckpointAsync("session", payload).AsTask();
        }

        if (record == "entry")
        {
            var transcript = new EfConversationTranscript<DemoContext>(
                database,
                database.Contexts,
                "demo",
                "document"
            );
            return () =>
                transcript.AppendAsync(
                    Guid.NewGuid(),
                    "message",
                    1,
                    payload,
                    DateTimeOffset.UtcNow,
                    Token
                );
        }

        var agent = new ChatClientAgent(new RecordingClient());
        var session = await agent.CreateSessionAsync(Token);
        var history = new EfChatHistoryProvider<DemoContext>(
            database,
            database.Contexts,
            "demo",
            "document",
            "editor"
        );
#pragma warning disable MAAI001 // Native successful-invocation hook stores one snapshot directly.
        return () =>
            history
                .InvokedAsync(
                    new(
                        agent,
                        session,
                        [new(ChatRole.User, "request")],
                        [new(ChatRole.Assistant, "response")]
                    ),
                    Token
                )
                .AsTask();
#pragma warning restore MAAI001
    }

    private static Task<int> RemovalAsync(DemoContext database, string removal) =>
        removal switch
        {
            "history removal" => AgentHistoryRetention.DeleteBatchAsync(
                database,
                "demo",
                "document",
                [],
                1,
                DateTimeOffset.UtcNow,
                10,
                Token
            ),
            "checkpoint removal" => AgentCheckpointRetention.DeleteBatchAsync(
                database,
                "demo",
                "document",
                [],
                1,
                DateTimeOffset.UtcNow,
                10,
                Token
            ),
            _ => ConversationTranscriptRetention.DeleteBatchAsync(
                database,
                "demo",
                DateTimeOffset.UtcNow,
                10,
                Token
            ),
        };

    // Counts the commands EF is about to send for the caller's context and the stores' own.
    private sealed class CommandCount : DbCommandInterceptor
    {
        public int Started { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Started++;
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            Started++;
            return ValueTask.FromResult(result);
        }
    }

    // Counts the transactions EF is about to begin for the caller's context and the stores' own.
    private sealed class TransactionCount : DbTransactionInterceptor
    {
        public int Started { get; private set; }

        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection,
            TransactionStartingEventData eventData,
            InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default
        )
        {
            Started++;
            return ValueTask.FromResult(result);
        }
    }
}
