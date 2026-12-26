using System.Text.Json;
using System.Text.Json.Serialization;
using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.Agents.AI;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;

namespace Gloaming.Agents.Behaviour;

// A stored checkpoint or snapshot that can no longer be read.
public abstract class UnreadableStateBehaviour(TestDatabase provider) : PersistenceProof(provider)
{
    [Fact]
    public async Task StoredCheckpoint_ThatIsNotJson_IsRejectedAsCorruptNamingTheCheckpoint() =>
        Assert.IsAssignableFrom<JsonException>(
            await UnreadableCheckpointAsync(database =>
                database
                    .Set<AgentCheckpoint>()
                    .ExecuteUpdateAsync(
                        set => set.SetProperty(row => row.Payload, "stored fragment"),
                        Token
                    )
            )
        );

    [Theory]
    [InlineData("stored fragment")]
    [InlineData("""{"stored":"fragment"}""")]
    [InlineData("null")]
    [InlineData("[null]")]
    public async Task StoredHistory_ThatIsNotAMessageList_IsRejectedAsCorruptNamingTheSnapshot(
        string messages
    )
    {
        var failure = await UnreadableHistoryAsync(database =>
            database
                .Set<AgentHistorySnapshot>()
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.Messages, messages), Token)
        );

        // A stored null parses, so only then is there no reader error to keep.
        if (messages is "null" or "[null]")
            Assert.Null(failure);
        else
            Assert.IsAssignableFrom<JsonException>(failure);
    }

    // A converter's own refusal is the consumer's exception, not the text reader's.
    [Fact]
    public async Task StoredHistory_TheConsumersConverterRefuses_KeepsTheConvertersException()
    {
        await using var database = Open(await DatabaseAsync());
        var converter = new RefusingRoleConverter();
        var options = new JsonSerializerOptions(AgentAbstractionsJsonUtilities.DefaultOptions);
        options.Converters.Add(converter);
        var history = new EfChatHistoryProvider<DemoContext>(
            database,
            database.Contexts,
            "demo",
            "document",
            "editor",
            serializerOptions: options
        );
        var agent = new ChatClientAgent(new RecordingClient());
        var session = await agent.CreateSessionAsync(Token);
#pragma warning disable MAAI001 // The native hooks write and read one snapshot directly.
        await history.InvokedAsync(
            new(agent, session, [new(ChatRole.User, "first")], [new(ChatRole.Assistant, "answer")]),
            Token
        );

        var refused = await Assert.ThrowsAsync<ArgumentException>(async () =>
            await history.InvokingAsync(new(agent, session, []), Token)
        );
#pragma warning restore MAAI001

        Assert.Same(converter.Refusal, refused);
    }

    // Changes the one stored checkpoint, reads it and returns the reader's own error.
    protected async Task<Exception?> UnreadableCheckpointAsync(Func<DemoContext, Task<int>> corrupt)
    {
        await using var database = Open(await DatabaseAsync());
        var store = new EfCheckpointStore<DemoContext>(
            database,
            database.Contexts,
            "demo",
            "document",
            cancellationToken: Token
        );
        var key = await store.CreateCheckpointAsync(
            "session",
            JsonSerializer.SerializeToElement("value")
        );
        Assert.Equal(1, await corrupt(database));

        var refused = await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await store.RetrieveCheckpointAsync("session", key)
        );

        Assert.Contains(key.CheckpointId, refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("fragment", refused.Message, StringComparison.Ordinal);
        return refused.InnerException;
    }

    // Changes the one stored snapshot, runs the next turn and returns the reader's own error.
    protected async Task<Exception?> UnreadableHistoryAsync(Func<DemoContext, Task<int>> corrupt)
    {
        await using var database = Open(await DatabaseAsync());
        var client = new RecordingClient();
        var agent = Agent(database, client);
        var session = await agent.CreateSessionAsync(Token);
        await agent.RunAsync("first", session, cancellationToken: Token);
        var snapshot = await database.Set<AgentHistorySnapshot>().AsNoTracking().SingleAsync(Token);
        Assert.Equal(1, await corrupt(database));

        var refused = await Assert.ThrowsAsync<InvalidDataException>(() =>
            agent.RunAsync("second", session, cancellationToken: Token)
        );

        Assert.Contains(snapshot.Id, refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("fragment", refused.Message, StringComparison.Ordinal);
        Assert.Single(client.Inputs);
        return refused.InnerException;
    }

    private sealed class RefusingRoleConverter : JsonConverter<ChatRole>
    {
        public ArgumentException Refusal { get; } = new("The role is refused.");

        public override ChatRole Read(
            ref Utf8JsonReader reader,
            Type typeToConvert,
            JsonSerializerOptions options
        ) => throw Refusal;

        public override void Write(
            Utf8JsonWriter writer,
            ChatRole value,
            JsonSerializerOptions options
        ) => writer.WriteStringValue(value.Value);
    }
}
