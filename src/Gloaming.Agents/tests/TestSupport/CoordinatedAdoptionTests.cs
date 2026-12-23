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

namespace Gloaming.Agents.TestSupport;

// A test-owned consumer that adopts all three stores through the save coordinator, registered
// in the test's own service collection; the sample's DemoContext registers them the same way.
public abstract partial class PersistenceTests
{
    private static readonly string[] Records = ["history", "checkpoint", "entry"];

    // The partition rule itself (modify, delete, foreign insert, key bounds) is proven without a
    // database in PartitionedRecordsTests, and the coordinator's two save paths in
    // DatabaseBehaviourTests. Here each registration only has to wire its own record type.
    public static TheoryData<string, bool> CoordinatedRejections()
    {
        var data = new TheoryData<string, bool>();
        foreach (string record in Records)
        foreach (bool foreignInsert in new[] { false, true })
            data.Add(record, foreignInsert);

        return data;
    }

    [Fact]
    public async Task Stores_WithTheSaveGuardRegistered_AppendAndRestore()
    {
        await using var services = await CoordinatedServicesAsync();
        var client = new RecordingClient();
        var session = await SeedCoordinatedAsync(services, client);

        await using var scope = services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<CoordinatedContext>();
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var checkpoints = new EfCheckpointStore<CoordinatedContext>(
            database,
            Contexts(scope),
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
                Contexts(scope),
                "demo",
                "document"
            ).ReadAsync(cancellationToken: Token)
        );
        Assert.Equal("\"visible\"", entry.Payload);

        var agent = CoordinatedAgent(database, Contexts(scope), client);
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
    public async Task RetainedDeleteOrForeignInsert_OnSave_IsRejectedBeforeAnyWrite(
        string record,
        bool foreignInsert
    )
    {
        await using var services = await CoordinatedServicesAsync();
        await SeedCoordinatedAsync(services, new RecordingClient());
        await using var scope = services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<CoordinatedContext>();
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        if (foreignInsert)
            database.Add(Record(record, "foreign"));
        else
            database.Entry(await RetainedAsync(database, record)).State = EntityState.Deleted;

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            database.SaveChangesAsync(Token)
        );

        Assert.Equal(
            foreignInsert
                ? "The record belongs to another partition."
                : "Retained records are immutable.",
            failure.Message
        );
        // Read in the same transaction: a delete or insert that had run would be visible here.
        Assert.Equal(1, await CountAsync(database, record));
        Assert.Equal(0, await CountAsync(database, record, "foreign"));
    }

    [Fact]
    public async Task Save_WithoutTheSaveGuardRegistration_IsRejectedSyncAndAsync()
    {
        await using var services = await CoordinatedServicesAsync(register: false);
        string expected =
            $"Register the 'partitioned-records' capability for {nameof(CoordinatedContext)} with services.AddPartitionedRecordsValidation.";
        foreach (bool synchronous in new[] { false, true })
        {
            // Each save path gets its own scope, so it starts from an unsaved context.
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
    public async Task Save_WithNoAdmittedPartition_FailsOnInsertAndPassesForUnchangedRecords()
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
    [InlineData("history")]
    [InlineData("checkpoint")]
    [InlineData("entry")]
    public async Task ResolvedPartitionKey_OneOverTheLimit_IsRejectedOnSave(string record)
    {
        string key = new('p', 201);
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
    public async Task Keys_AtTheLimit_AreAdmittedByEveryStoreAndTheSaveGuard()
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
                Contexts(scope),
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
                Contexts(scope),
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
                        Contexts(scope),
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
            Contexts(scope),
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
    public async Task Key_BlankOrOneOverTheLimit_IsRejectedNamingItsParameter()
    {
        await using var database = Open(provider.UnreachableConnection);
        AssertConstructorKey("partitionKey", key => new EfChatHistoryProvider<DemoContext>(
            database,
            database.Contexts,
            key,
            "document",
            "editor"
        ));
        AssertConstructorKey("conversationKey", key => new EfChatHistoryProvider<DemoContext>(
            database,
            database.Contexts,
            "demo",
            key,
            "editor"
        ));
        AssertConstructorKey("agentKey", key => new EfChatHistoryProvider<DemoContext>(
            database,
            database.Contexts,
            "demo",
            "document",
            key
        ));
        AssertConstructorKey("partitionKey", key => new EfCheckpointStore<DemoContext>(
            database,
            database.Contexts,
            key,
            "document",
            cancellationToken: Token
        ));
        AssertConstructorKey("conversationKey", key => new EfCheckpointStore<DemoContext>(
            database,
            database.Contexts,
            "demo",
            key,
            cancellationToken: Token
        ));
        AssertConstructorKey("partitionKey", key => new EfConversationTranscript<DemoContext>(
            database,
            database.Contexts,
            key,
            "document"
        ));
        AssertConstructorKey("conversationKey", key => new EfConversationTranscript<DemoContext>(
            database,
            database.Contexts,
            "demo",
            key
        ));
        var store = new EfCheckpointStore<DemoContext>(
            database,
            database.Contexts,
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
    public async Task RestoredSessionKey_BlankOrOneOverTheLimit_IsRejectedOnLoadAndStore()
    {
        var connection = await DatabaseAsync();
        var client = new RecordingClient();
        JsonElement serialized;
        string sessionKey;
        await using (var database = Open(connection))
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
            await using var database = Open(connection);
            var history = new EfChatHistoryProvider<DemoContext>(
                database,
                database.Contexts,
                "demo",
                "document",
                "editor"
            );
            var agent = new ChatClientAgent(
                client,
                new ChatClientAgentOptions { ChatHistoryProvider = history }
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
                await history.InvokedAsync(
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
    public async Task KeyColumns_InTheProviderSchema_CarryTheLimitWhereTheDatabaseDeclaresLength()
    {
        var connection = await DatabaseAsync();
        await using var database = Open(connection);
        string sql = provider.TextColumnLengthsSql(
            "documents",
            ["agent_history", "agent_checkpoints", "conversation_entries"]
        );
        var columns = await database.Database.SqlQueryRaw<string>(sql).ToArrayAsync(Token);
        string[] bounded =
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
        ];

        if (provider.DeclaresTextLength)
            Assert.Equal(bounded, columns.Order(StringComparer.Ordinal));
        else
            // SQLite declares every string column TEXT with no length, and also stores the
            // entry's Guid and DateTimeOffset as TEXT: no key column is bounded by the schema,
            // only by the stores' own key checks.
            Assert.Equal(
                bounded
                    .Select(x => x[..(x.IndexOf('=', StringComparison.Ordinal) + 1)])
                    .Concat(["conversation_entries.Id=", "conversation_entries.OccurredAt="])
                    .Order(StringComparer.Ordinal),
                columns.Order(StringComparer.Ordinal)
            );
    }

    private async Task<ServiceProvider> CoordinatedServicesAsync(bool register = true)
    {
        string connection = await provider.CreateDatabaseAsync(Token);
        var services = new ServiceCollection();
        services.AddScoped<AdmittedPartition>();
        // Also registers the scoped context itself. The scoped factory gives the stores' contexts the
        // operation's admitted partition.
        services.AddDbContextFactory<CoordinatedContext>(
            (capabilities, options) =>
            {
                provider.Use(options, connection);
                // Without the registration only this call installs the save coordinator.
                if (!register)
                    options.ConfigureGloamingCapabilities<CoordinatedContext>(capabilities);
            },
            ServiceLifetime.Scoped
        );
        if (register)
            services.AddPartitionedRecordsValidation<CoordinatedContext>(database =>
                database.Partition
            );

        var built = services.BuildServiceProvider(validateScopes: true);
        try
        {
            await using var scope = built.CreateAsyncScope();
            await scope
                .ServiceProvider.GetRequiredService<CoordinatedContext>()
                .Database.EnsureCreatedAsync(Token);
            return built;
        }
        catch
        {
            await built.DisposeAsync();
            throw;
        }
    }

    private static IDbContextFactory<CoordinatedContext> Contexts(AsyncServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<IDbContextFactory<CoordinatedContext>>();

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
            Contexts(scope),
            "demo",
            "document",
            cancellationToken: Token
        ).CreateCheckpointAsync("session", JsonSerializer.SerializeToElement("checkpoint"));
        await new EfConversationTranscript<CoordinatedContext>(
            database,
            Contexts(scope),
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
        var agent = CoordinatedAgent(database, Contexts(scope), client);
        var session = await agent.CreateSessionAsync(Token);
        await agent.RunAsync("seeded-marker", session, cancellationToken: Token);
        var serialized = await agent.SerializeSessionAsync(session, cancellationToken: Token);
        await transaction.CommitAsync(Token);
        return serialized;
    }

    private static ChatClientAgent CoordinatedAgent(
        CoordinatedContext database,
        IDbContextFactory<CoordinatedContext> contexts,
        RecordingClient client
    ) =>
        new(
            client,
            new ChatClientAgentOptions
            {
                ChatHistoryProvider = new EfChatHistoryProvider<CoordinatedContext>(
                    database,
                    contexts,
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
}

// The consumer's operation scope admits one partition before its context saves.
public sealed class AdmittedPartition
{
    public string? Key { get; set; } = "demo";
}

public sealed class CoordinatedContext(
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
