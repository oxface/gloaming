using System.Text.Json;
using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Conversations.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;
using Microsoft.Agents.AI;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.AI;

namespace Gloaming.Agents.Behaviour;

// A read may run without a transaction, but not outside the one that the caller believes it is in.
public abstract partial class PersistenceBehaviour
{
    [Theory]
    [InlineData("history")]
    [InlineData("checkpoint")]
    [InlineData("checkpoints")]
    [InlineData("transcript")]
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

    private static EfChatHistoryProvider<DemoContext> History(DemoContext database) =>
        new(database, database.Contexts, "demo", "document", "editor");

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

        if (read == "transcript")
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
            return async () => (await transcript.ReadAsync(cancellationToken: Token)).Count;
        }

        var agent = new ChatClientAgent(new RecordingClient());
        var session = await agent.CreateSessionAsync(Token);
        var history = History(database);
#pragma warning disable MAAI001 // The native hooks write and read one snapshot directly.
        await history.InvokedAsync(new(agent, session, [new(ChatRole.User, "request")], []), Token);
        return async () => (await history.InvokingAsync(new(agent, session, []), Token)).Count();
#pragma warning restore MAAI001
    }
}
