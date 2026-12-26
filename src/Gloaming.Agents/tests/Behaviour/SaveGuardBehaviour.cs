using System.Text.Json;
using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Conversations.EntityFrameworkCore;
using Gloaming.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.Agents.AI;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Agents.Behaviour;

// A test-owned consumer that adopts all three stores through the save coordinator, registered
// in the test's own service collection; the sample's DemoContext registers them the same way.
public abstract class SaveGuardBehaviour(TestDatabase provider) : PersistenceProof(provider)
{
    private static readonly string[] Records = ["history", "checkpoint", "entry"];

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

    // The partition rule is proven without a database in PartitionedRecordsTests, the
    // coordinator's two save paths in DatabaseBehaviour and each mapping's demand for the
    // guard in RecordMappingTests. One record type shows the registered guard at work.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetainedDeleteOrForeignInsert_OnSave_IsRejectedBeforeAnyWrite(
        bool foreignInsert
    )
    {
        await using var services = await CoordinatedServicesAsync();
        await SeedCoordinatedAsync(services, new RecordingClient());
        await using var scope = services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<CoordinatedContext>();
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        if (foreignInsert)
            database.Add(Record("entry", "foreign"));
        else
            database.Entry(await RetainedAsync(database, "entry")).State = EntityState.Deleted;

        await Assert.ThrowsAsync<InvalidOperationException>(() => database.SaveChangesAsync(Token));
        // Read in the same transaction: a delete or insert that had run would be visible here.
        Assert.Equal(1, await CountAsync(database, "entry"));
        Assert.Equal(0, await CountAsync(database, "entry", "foreign"));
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
            Assert.Throws<NoPartitionAdmittedException>(() => writer.SaveChanges());
        }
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

    private async Task<ServiceProvider> CoordinatedServicesAsync()
    {
        string connection = await Provider.CreateDatabaseAsync(Token);
        var services = new ServiceCollection();
        services.AddScoped<AdmittedPartition>();
        // Also registers the scoped context itself. The scoped factory gives the stores' contexts the
        // operation's admitted partition.
        services.AddDbContextFactory<CoordinatedContext>(
            options => Provider.Use(options, connection),
            ServiceLifetime.Scoped
        );
        services.AddPartitionedRecordsSaveGuard<CoordinatedContext>(database => database.Partition);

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
