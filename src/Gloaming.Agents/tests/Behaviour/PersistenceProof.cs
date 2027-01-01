using System.Text.Json;
using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Conversations.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.Agents.AI;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.AI;

namespace Gloaming.Agents.Behaviour;

// What the persistence behaviours share: the sample's consumer context on a fresh database, an agent
// whose history is stored in it, and the helpers that more than one of them uses.
public abstract class PersistenceProof(TestDatabase provider)
{
    protected static CancellationToken Token => TestContext.Current.CancellationToken;

    protected TestDatabase Provider => provider;

    protected async Task<string> DatabaseAsync()
    {
        var connection = await provider.CreateDatabaseAsync(Token);
        // With the table of the heads, which the sample's own model doesn't map.
        await using var database = OpenWithHeads(connection);
        await database.Database.EnsureCreatedAsync(Token);
        return connection;
    }

    // The sample's runtime options on this database.
    protected DbContextOptions<DemoContext> Options(
        string connection,
        params IInterceptor[] interceptors
    ) => DemoContext.Options(options => provider.Use(options, connection), interceptors);

    protected DemoContext Open(string connection, string partition = "demo") =>
        new(Options(connection), partition);

    // For a proof that removes entries, which requires the heads.
    protected DemoContext OpenWithHeads(string connection, params IInterceptor[] interceptors) =>
        new(ConversationHeadsModel.Options(provider, connection, interceptors));

    protected static ChatClientAgent Agent(
        DemoContext database,
        RecordingClient client,
        string conversation = "document",
        string agentKey = "editor",
        IChatReducer? reducer = null
    ) =>
        new(
            client,
            new ChatClientAgentOptions
            {
                Id = "independent-agent",
                ChatHistoryProvider = new EfChatHistoryProvider<DemoContext>(
                    database,
                    database.Contexts,
                    database.Partition,
                    conversation,
                    agentKey,
                    reducer
                ),
            }
        );

    protected static EfChatHistoryProvider<DemoContext> History(DemoContext database) =>
        new(database, database.Contexts, "demo", "document", "editor");

    protected static EfCheckpointStore<DemoContext> Checkpoints(
        DemoContext database,
        CancellationToken cancellationToken
    ) =>
        new(
            database,
            database.Contexts,
            database.Partition,
            "document",
            cancellationToken: cancellationToken
        );

    protected static EfConversationTranscript<DemoContext> Transcript(DemoContext database) =>
        new(database, database.Contexts, database.Partition, "document");

    // Counts the rows of a store's table, in one partition or in all.
    protected static Task<int> CountAsync(
        DbContext database,
        string record,
        string? partition = null
    ) =>
        record switch
        {
            "history" => database
                .Set<AgentHistorySnapshot>()
                .AsNoTracking()
                .CountAsync(x => partition == null || x.PartitionKey == partition, Token),
            "checkpoint" => database
                .Set<AgentCheckpoint>()
                .AsNoTracking()
                .CountAsync(x => partition == null || x.PartitionKey == partition, Token),
            _ => database
                .Set<ConversationEntry>()
                .AsNoTracking()
                .CountAsync(x => partition == null || x.PartitionKey == partition, Token),
        };

    // A JSON string of exactly the given number of UTF-8 bytes. "Å" is one UTF-16 code unit and two
    // UTF-8 bytes, so a length-based measure would admit an over-budget value.
    protected static JsonDocument Checkpoint(int bytes) =>
        JsonDocument.Parse(
            "\"" + new string('Å', (bytes - 2) / 2) + new string('x', (bytes - 2) % 2) + "\""
        );

    protected sealed class LastTurnReducer : IChatReducer
    {
        public Task<IEnumerable<ChatMessage>> ReduceAsync(
            IEnumerable<ChatMessage> messages,
            CancellationToken cancellationToken = default
        ) => Task.FromResult(messages.TakeLast(2));
    }
}
