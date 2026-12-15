using System.Text.Json;
using AgentPersistenceDemo;
using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Conversations.EntityFrameworkCore;
using Gloaming.EntityFrameworkCore;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Agents.Persistence.Tests;

// A test-owned consumer that adopts all three stores through the EF save coordinator.
// The sample's DemoContext is the coordinator-free consumer that calls the manual validators.
public sealed partial class PersistenceTests
{
    private static readonly string[] Records = ["history", "checkpoint", "entry"];

    public static TheoryData<string, RetainedChange, bool> CoordinatedRejections()
    {
        var data = new TheoryData<string, RetainedChange, bool>();
        foreach (string record in Records)
        foreach (var change in Enum.GetValues<RetainedChange>())
        foreach (bool synchronous in new[] { false, true })
            data.Add(record, change, synchronous);

        return data;
    }

    public static TheoryData<string, int> InvalidResolvedPartitions()
    {
        var data = new TheoryData<string, int>();
        foreach (string record in Records)
        foreach (int length in new[] { 0, 201 })
            data.Add(record, length);

        return data;
    }

    [Fact]
    public async Task Coordinated_StoresAppendAndRestore_ThroughRegisteredValidation()
    {
        await using var services = await CoordinatedServicesAsync();
        var client = new RecordingClient();
        var session = await SeedCoordinatedAsync(services, client);

        await using var scope = services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<CoordinatedContext>();
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var checkpoints = new EfCheckpointStore<CoordinatedContext>(
            database,
            "demo",
            "document",
            cancellationToken: Token
        );
        var checkpoint = Assert.Single(await checkpoints.RetrieveIndexAsync("session"));
        Assert.Equal(
            "checkpoint",
            (await checkpoints.RetrieveCheckpointAsync("session", checkpoint)).GetString()
        );
        var entry = Assert.Single(
            await new EfConversationTranscript<CoordinatedContext>(
                database,
                "demo",
                "document"
            ).ReadAsync(cancellationToken: Token)
        );
        Assert.Equal("\"visible\"", entry.Payload);

        var agent = CoordinatedAgent(database, client);
        await agent.RunAsync(
            "continued",
            await agent.DeserializeSessionAsync(session, cancellationToken: Token),
            cancellationToken: Token
        );
        Assert.Contains("seeded-marker", client.Inputs[^1], StringComparison.Ordinal);
        await transaction.CommitAsync(Token);
        Assert.Equal(2, await database.Set<AgentHistorySnapshot>().CountAsync(Token));
    }

    [Theory]
    [MemberData(nameof(CoordinatedRejections))]
    public async Task Coordinated_RetainedChangeOrForeignInsert_RejectsBeforeSaving(
        string record,
        RetainedChange change,
        bool synchronous
    )
    {
        await using var services = await CoordinatedServicesAsync();
        await SeedCoordinatedAsync(services, new RecordingClient());
        await using var scope = services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<CoordinatedContext>();
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        if (change == RetainedChange.ForeignInsert)
            database.Add(Record(record, "foreign"));
        else
            database.Entry(await RetainedAsync(database, record)).State =
                change == RetainedChange.Modify ? EntityState.Modified : EntityState.Deleted;

        var failure = synchronous
            ? Assert.Throws<InvalidOperationException>(() => database.SaveChanges())
            : await Assert.ThrowsAsync<InvalidOperationException>(() =>
                database.SaveChangesAsync(Token)
            );

        Assert.Equal(
            change == RetainedChange.ForeignInsert
                ? "The record belongs to another partition."
                : "Retained records are immutable.",
            failure.Message
        );
        // Read in the same transaction: a delete or insert that had run would be visible here.
        Assert.Equal(1, await CountAsync(database, record));
        Assert.Equal(0, await CountAsync(database, record, "foreign"));
    }

    [Theory]
    [InlineData("agent-history", "AddAgentHistoryValidation")]
    [InlineData("agent-checkpoints", "AddAgentCheckpointsValidation")]
    [InlineData("conversation-transcript", "AddConversationTranscriptValidation")]
    public async Task Coordinated_OmittedRegistration_RejectsBothSavePaths(
        string omitted,
        string registration
    )
    {
        await using var services = await CoordinatedServicesAsync(omitted);
        string expected =
            $"Register the '{omitted}' capability for {nameof(CoordinatedContext)} with services.{registration}.";
        foreach (bool synchronous in new[] { false, true })
        {
            // A failed save latches its context, so each save path gets a fresh scope.
            await using var scope = services.CreateAsyncScope();
            var database = scope.ServiceProvider.GetRequiredService<CoordinatedContext>();
            database.Add(Record("entry", "demo"));

            var failure = synchronous
                ? Assert.Throws<InvalidOperationException>(() => database.SaveChanges())
                : await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    database.SaveChangesAsync(Token)
                );

            Assert.Equal(expected, failure.Message);
        }
    }

    [Fact]
    public async Task Coordinated_UnadmittedPartition_IsResolvedOnlyForInserts()
    {
        await using var services = await CoordinatedServicesAsync();
        await SeedCoordinatedAsync(services, new RecordingClient());
        await using var scope = services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<AdmittedPartition>().Key = null;
        var database = scope.ServiceProvider.GetRequiredService<CoordinatedContext>();
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        foreach (string record in Records)
            await RetainedAsync(database, record);

        Assert.Equal(0, await database.SaveChangesAsync(Token));
        foreach (string record in Records)
        {
            await using var inserting = services.CreateAsyncScope();
            inserting.ServiceProvider.GetRequiredService<AdmittedPartition>().Key = null;
            var writer = inserting.ServiceProvider.GetRequiredService<CoordinatedContext>();
            writer.Add(Record(record, "demo"));
            var failure = Assert.Throws<InvalidOperationException>(() => writer.SaveChanges());
            Assert.Equal("No partition is admitted.", failure.Message);
        }
    }

    [Theory]
    [MemberData(nameof(InvalidResolvedPartitions))]
    public async Task Coordinated_InvalidResolvedPartition_RejectsInsert(string record, int length)
    {
        string key = length == 0 ? " " : new string('p', length);
        await using var services = await CoordinatedServicesAsync();
        await using var scope = services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<AdmittedPartition>().Key = key;
        var database = scope.ServiceProvider.GetRequiredService<CoordinatedContext>();
        database.Add(Record(record, key));

        var failure = await Assert.ThrowsAsync<ArgumentException>(() =>
            database.SaveChangesAsync(Token)
        );

        Assert.Equal("partitionKey", failure.ParamName);
    }

    [Fact]
    public async Task Keys_AtTheBound_RoundTripThroughEveryStoreAndTheCoordinator()
    {
        string partition = new('p', 200);
        string conversation = new('c', 200);
        string session = new('s', 200);
        await using var services = await CoordinatedServicesAsync();
        await using var scope = services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<AdmittedPartition>().Key = partition;
        var database = scope.ServiceProvider.GetRequiredService<CoordinatedContext>();
        await using (var transaction = await database.Database.BeginTransactionAsync(Token))
        {
            var checkpoints = new EfCheckpointStore<CoordinatedContext>(
                database,
                partition,
                conversation,
                cancellationToken: Token
            );
            var parent = await checkpoints.CreateCheckpointAsync(
                session,
                JsonSerializer.SerializeToElement("first")
            );
            await checkpoints.CreateCheckpointAsync(
                session,
                JsonSerializer.SerializeToElement("second"),
                parent
            );
            await new EfConversationTranscript<CoordinatedContext>(
                database,
                partition,
                conversation
            ).AppendAsync(
                Guid.NewGuid(),
                "message",
                1,
                JsonSerializer.SerializeToElement("visible"),
                DateTimeOffset.UtcNow,
                Token
            );
            var agent = new ChatClientAgent(
                new RecordingClient(),
                new ChatClientAgentOptions
                {
                    ChatHistoryProvider = new EfChatHistoryProvider<CoordinatedContext>(
                        database,
                        partition,
                        conversation,
                        new string('a', 200)
                    ),
                }
            );
            var agentSession = await agent.CreateSessionAsync(Token);
            await agent.RunAsync("first", agentSession, cancellationToken: Token);
            await agent.RunAsync("second", agentSession, cancellationToken: Token);
            await transaction.CommitAsync(Token);
        }

        var stored = new EfCheckpointStore<CoordinatedContext>(
            database,
            partition,
            conversation,
            cancellationToken: Token
        );
        Assert.Equal(2, (await stored.RetrieveIndexAsync(session)).Count());
        Assert.Single(
            await database
                .Set<AgentHistorySnapshot>()
                .Where(x => x.ParentId != null)
                .ToArrayAsync(Token)
        );
        Assert.Single(await database.Set<ConversationEntry>().ToArrayAsync(Token));
    }

    [Fact]
    public async Task Keys_BeyondTheBoundOrBlank_RejectWithTheirParameterName()
    {
        await using var database = DemoContext.Open("Host=unused");
        AssertConstructorKey("partitionKey", key => new EfChatHistoryProvider<DemoContext>(
            database,
            key,
            "document",
            "editor"
        ));
        AssertConstructorKey("conversationKey", key => new EfChatHistoryProvider<DemoContext>(
            database,
            "demo",
            key,
            "editor"
        ));
        AssertConstructorKey("agentKey", key => new EfChatHistoryProvider<DemoContext>(
            database,
            "demo",
            "document",
            key
        ));
        AssertConstructorKey("partitionKey", key => new EfCheckpointStore<DemoContext>(
            database,
            key,
            "document",
            cancellationToken: Token
        ));
        AssertConstructorKey("conversationKey", key => new EfCheckpointStore<DemoContext>(
            database,
            "demo",
            key,
            cancellationToken: Token
        ));
        AssertConstructorKey("partitionKey", key => new EfConversationTranscript<DemoContext>(
            database,
            key,
            "document"
        ));
        AssertConstructorKey("conversationKey", key => new EfConversationTranscript<DemoContext>(
            database,
            "demo",
            key
        ));
        AssertKey("partitionKey", key => database.ValidateAgentHistoryChanges(key));
        AssertKey("partitionKey", key => database.ValidateAgentCheckpointsChanges(key));
        AssertKey("partitionKey", key => database.ValidateConversationTranscriptChanges(key));

        var store = new EfCheckpointStore<DemoContext>(
            database,
            "demo",
            "document",
            cancellationToken: Token
        );
        var checkpoint = new CheckpointInfo("session", "checkpoint");
        foreach (string key in new[] { " ", new string('s', 201) })
        {
            await AssertSessionAsync(() => store.RetrieveIndexAsync(key).AsTask());
            await AssertSessionAsync(() =>
                store
                    .CreateCheckpointAsync(key, JsonSerializer.SerializeToElement("value"))
                    .AsTask()
            );
            await AssertSessionAsync(() => store.RetrieveCheckpointAsync(key, checkpoint).AsTask());
        }

        static void AssertKey(string parameter, Action<string> use)
        {
            use(new string('k', 200));
            foreach (string key in new[] { " ", new string('k', 201) })
                Assert.Equal(parameter, Assert.Throws<ArgumentException>(() => use(key)).ParamName);
        }

        static void AssertConstructorKey(string parameter, Func<string, object> create) =>
            AssertKey(parameter, key => Assert.NotNull(create(key)));

        static async Task AssertSessionAsync(Func<Task> use) =>
            Assert.Equal("sessionId", (await Assert.ThrowsAsync<ArgumentException>(use)).ParamName);
    }

    [Fact]
    public async Task History_RestoredSessionKeyBeyondTheBoundOrBlank_RejectsLoadAndStore()
    {
        var connection = await DatabaseAsync();
        var client = new RecordingClient();
        JsonElement serialized;
        string sessionKey;
        await using (var database = DemoContext.Open(connection))
        {
            var agent = Agent(database, client);
            var session = await agent.CreateSessionAsync(Token);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            await agent.RunAsync("first", session, cancellationToken: Token);
            serialized = await agent.SerializeSessionAsync(session, cancellationToken: Token);
            sessionKey = (
                await database.Set<AgentHistorySnapshot>().AsNoTracking().SingleAsync(Token)
            ).SessionKey;
            await transaction.CommitAsync(Token);
        }

        foreach (string invalid in new[] { " ", new string('s', 201) })
        {
            using var document = JsonDocument.Parse(
                serialized.GetRawText().Replace(sessionKey, invalid, StringComparison.Ordinal)
            );
            await using var database = DemoContext.Open(connection);
            var provider = new EfChatHistoryProvider<DemoContext>(
                database,
                "demo",
                "document",
                "editor"
            );
            var agent = new ChatClientAgent(
                client,
                new ChatClientAgentOptions { ChatHistoryProvider = provider }
            );
            var session = await agent.DeserializeSessionAsync(
                document.RootElement,
                cancellationToken: Token
            );
            var load = await Assert.ThrowsAsync<ArgumentException>(() =>
                agent.RunAsync("load", session, cancellationToken: Token)
            );
            Assert.Equal("session", load.ParamName);

            await using var transaction = await database.Database.BeginTransactionAsync(Token);
#pragma warning disable MAAI001 // Native successful-invocation hook reaches the store path directly.
            var store = await Assert.ThrowsAsync<ArgumentException>(async () =>
                await provider.InvokedAsync(
                    new(
                        agent,
                        session,
                        [new(ChatRole.User, "request")],
                        [new(ChatRole.Assistant, "response")]
                    ),
                    Token
                )
            );
#pragma warning restore MAAI001
            Assert.Equal("session", store.ParamName);
            Assert.Equal(1, await database.Set<AgentHistorySnapshot>().CountAsync(Token));
        }
    }

    [Fact]
    public async Task Mapping_KeyColumns_AreBoundedInTheProviderSchema()
    {
        var connection = await DatabaseAsync();
        await using var database = DemoContext.Open(connection);
        var columns = await database
            .Database.SqlQueryRaw<string>(
                """
                SELECT table_name || '.' || column_name || '='
                    || coalesce(character_maximum_length::text, '') AS "Value"
                FROM information_schema.columns
                WHERE table_schema = 'documents' AND data_type IN ('character varying', 'text')
                    AND table_name IN ('agent_history', 'agent_checkpoints', 'conversation_entries')
                """
            )
            .ToArrayAsync(Token);

        Assert.Equal(
            [
                "agent_checkpoints.CheckpointId=200",
                "agent_checkpoints.ConversationKey=200",
                "agent_checkpoints.ParentId=200",
                "agent_checkpoints.PartitionKey=200",
                "agent_checkpoints.Payload=",
                "agent_checkpoints.SessionId=200",
                "agent_history.AgentKey=200",
                "agent_history.ConversationKey=200",
                "agent_history.Id=200",
                "agent_history.Messages=",
                "agent_history.ParentId=200",
                "agent_history.PartitionKey=200",
                "agent_history.SessionKey=200",
                "conversation_entries.ConversationKey=200",
                "conversation_entries.PartitionKey=200",
                "conversation_entries.Payload=",
                "conversation_entries.Type=100",
            ],
            columns.Order(StringComparer.Ordinal)
        );
    }

    private async Task<ServiceProvider> CoordinatedServicesAsync(string? omitted = null)
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        var services = new ServiceCollection();
        services.AddScoped<AdmittedPartition>();
        services.AddDbContext<CoordinatedContext>(
            (provider, options) =>
                options
                    .UseNpgsql(connection)
                    .ConfigureGloamingCapabilities<CoordinatedContext>(provider)
        );
        if (omitted != "agent-history")
            services.AddAgentHistoryValidation<CoordinatedContext>(database => database.Partition);

        if (omitted != "agent-checkpoints")
            services.AddAgentCheckpointsValidation<CoordinatedContext>(database =>
                database.Partition
            );

        if (omitted != "conversation-transcript")
            services.AddConversationTranscriptValidation<CoordinatedContext>(database =>
                database.Partition
            );

        var provider = services.BuildServiceProvider(validateScopes: true);
        try
        {
            await using var scope = provider.CreateAsyncScope();
            await scope
                .ServiceProvider.GetRequiredService<CoordinatedContext>()
                .Database.EnsureCreatedAsync(Token);
            return provider;
        }
        catch
        {
            await provider.DisposeAsync();
            throw;
        }
    }

    // Appends one record to each store and returns the agent's serialized session.
    private static async Task<JsonElement> SeedCoordinatedAsync(
        ServiceProvider services,
        RecordingClient client
    )
    {
        await using var scope = services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<CoordinatedContext>();
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await new EfCheckpointStore<CoordinatedContext>(
            database,
            "demo",
            "document",
            cancellationToken: Token
        ).CreateCheckpointAsync("session", JsonSerializer.SerializeToElement("checkpoint"));
        await new EfConversationTranscript<CoordinatedContext>(
            database,
            "demo",
            "document"
        ).AppendAsync(
            Guid.NewGuid(),
            "message",
            1,
            JsonSerializer.SerializeToElement("visible"),
            DateTimeOffset.UtcNow,
            Token
        );
        var agent = CoordinatedAgent(database, client);
        var session = await agent.CreateSessionAsync(Token);
        await agent.RunAsync("seeded-marker", session, cancellationToken: Token);
        var serialized = await agent.SerializeSessionAsync(session, cancellationToken: Token);
        await transaction.CommitAsync(Token);
        return serialized;
    }

    private static ChatClientAgent CoordinatedAgent(
        CoordinatedContext database,
        RecordingClient client
    ) =>
        new(
            client,
            new ChatClientAgentOptions
            {
                ChatHistoryProvider = new EfChatHistoryProvider<CoordinatedContext>(
                    database,
                    "demo",
                    "document",
                    "editor"
                ),
            }
        );

    private static async Task<object> RetainedAsync(DbContext database, string record) =>
        record switch
        {
            "history" => await database.Set<AgentHistorySnapshot>().SingleAsync(Token),
            "checkpoint" => await database.Set<AgentCheckpoint>().SingleAsync(Token),
            _ => await database.Set<ConversationEntry>().SingleAsync(Token),
        };

    private static Task<int> CountAsync(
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

    private static object Record(string record, string partition) =>
        record switch
        {
            "history" => new AgentHistorySnapshot
            {
                PartitionKey = partition,
                ConversationKey = "document",
                AgentKey = "editor",
                SessionKey = "session",
                Id = "inserted",
                Messages = "[]",
            },
            "checkpoint" => new AgentCheckpoint
            {
                PartitionKey = partition,
                ConversationKey = "document",
                SessionId = "inserted",
                CheckpointId = "inserted",
                Sequence = 1,
                Payload = "{}",
            },
            _ => new ConversationEntry
            {
                PartitionKey = partition,
                ConversationKey = "document",
                Id = Guid.NewGuid(),
                Sequence = 2,
                Type = "message",
                SchemaVersion = 1,
                Payload = "{}",
            },
        };

    public enum RetainedChange
    {
        Modify = 1,
        Delete = 2,
        ForeignInsert = 3,
    }
}

// The consumer's operation scope admits one partition before its context saves.
internal sealed class AdmittedPartition
{
    public string? Key { get; set; } = "demo";
}

internal sealed class CoordinatedContext(
    DbContextOptions<CoordinatedContext> options,
    AdmittedPartition admitted
) : DbContext(options)
{
    public string Partition =>
        admitted.Key ?? throw new InvalidOperationException("No partition is admitted.");

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ConfigureAgentHistory("documents");
        modelBuilder.ConfigureAgentCheckpoints("documents");
        modelBuilder.ConfigureConversationTranscript("documents");
    }
}
