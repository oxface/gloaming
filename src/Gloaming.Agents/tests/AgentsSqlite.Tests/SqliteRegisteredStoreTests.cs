using System.Text.Json;
using Gloaming.Agents.Behaviour;
using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Conversations.EntityFrameworkCore;
using Gloaming.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.Agents.AI;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Agents.Sqlite.Tests;

// The stores opened from the services that an application registers. SQLite is enough: which context
// and factory a store gets, and what Open passes on, depends on no database.
public sealed class SqliteRegisteredStoreTests(SqliteFixture sqlite)
    : PersistenceProof(new SqliteDatabase(sqlite))
{
    // The operation's partition. AdmittedPartition starts with "demo", which is what the services of
    // the root scope keep.
    private const string Partition = "sales";

    [Theory]
    [InlineData("history")]
    [InlineData("checkpoint")]
    [InlineData("entry")]
    public async Task OpenedStore_WithTheScopedFactory_WritesInTheCallersTransaction(string record)
    {
        await using var services = await ServicesAsync(
            services =>
                services.AddDbContextFactory<CoordinatedContext>(Use, ServiceLifetime.Scoped),
            validate: true
        );

        await using (var scope = Operation(services))
        {
            var database = scope.ServiceProvider.GetRequiredService<CoordinatedContext>();
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            await WriteAsync(scope, record);
            Assert.Equal(1, await CountAsync(database, record, Partition));
            await transaction.RollbackAsync(Token);
            Assert.Equal(0, await CountAsync(database, record));
        }

        await using (var scope = Operation(services))
        {
            var database = scope.ServiceProvider.GetRequiredService<CoordinatedContext>();
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            await WriteAsync(scope, record);
            await transaction.CommitAsync(Token);
        }

        await using var fresh = Operation(services);
        Assert.Equal(
            1,
            await CountAsync(
                fresh.ServiceProvider.GetRequiredService<CoordinatedContext>(),
                record,
                Partition
            )
        );
    }

    // Without scope validation, the factory's contexts get the services of the root scope and admit
    // its partition. With the factory's registration alone, the injected context gets them too.
    [Theory]
    [InlineData("history", false)]
    [InlineData("checkpoint", false)]
    [InlineData("entry", false)]
    [InlineData("history", true)]
    [InlineData("checkpoint", true)]
    [InlineData("entry", true)]
    public async Task OpenedStore_WithTheDefaultFactoryLifetimeAndNoScopeValidation_IsRejectedAndStoresNoRow(
        string record,
        bool besideAddDbContext
    )
    {
        await using var services = await ServicesAsync(
            services =>
            {
                if (besideAddDbContext)
                    services.AddDbContext<CoordinatedContext>(Use);
                services.AddDbContextFactory<CoordinatedContext>(Use);
            },
            validate: false
        );
        await using var scope = Operation(services);
        var database = scope.ServiceProvider.GetRequiredService<CoordinatedContext>();
        Assert.Equal(besideAddDbContext ? Partition : "demo", database.Partition);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);

        await Assert.ThrowsAsync<InvalidOperationException>(() => WriteAsync(scope, record));

        Assert.Equal(0, await CountAsync(database, record));
    }

    // The comparison of the parameters can't see an optional argument that Open drops.
    [Fact]
    public async Task Open_WithEveryOption_PassesItToTheStore()
    {
        await using var services = await ServicesAsync(
            services =>
                services.AddDbContextFactory<CoordinatedContext>(Use, ServiceLifetime.Scoped),
            validate: true
        );
        await using var scope = Operation(services);
        var database = scope.ServiceProvider.GetRequiredService<CoordinatedContext>();
        var history = scope.ServiceProvider.GetRequiredService<AgentHistory<CoordinatedContext>>();
        var checkpoints = scope.ServiceProvider.GetRequiredService<
            AgentCheckpoints<CoordinatedContext>
        >();
        var transcripts = scope.ServiceProvider.GetRequiredService<
            ConversationTranscripts<CoordinatedContext>
        >();
        var clock = new FixedClock(new(2026, 10, 9, 10, 30, 0, TimeSpan.Zero));
        var value = JsonSerializer.SerializeToElement("value");

        await StoreHistoryAsync(
            history.Open(
                Partition,
                "order",
                "assistant",
                new LastMessageReducer(),
                new(AgentAbstractionsJsonUtilities.DefaultOptions) { WriteIndented = true },
                timeProvider: clock
            )
        );
        await checkpoints
            .Open(Partition, "order", timeProvider: clock, cancellationToken: Token)
            .CreateCheckpointAsync("session", value);

        var snapshot = await database.Set<AgentHistorySnapshot>().AsNoTracking().SingleAsync(Token);
        Assert.Equal("order", snapshot.ConversationKey);
        Assert.Equal("assistant", snapshot.AgentKey);
        Assert.Equal(clock.GetUtcNow(), snapshot.RecordedAt);
        Assert.Contains('\n', snapshot.Messages);
        Assert.DoesNotContain("request", snapshot.Messages);
        Assert.Contains("response", snapshot.Messages);
        var checkpoint = await database.Set<AgentCheckpoint>().AsNoTracking().SingleAsync(Token);
        Assert.Equal("order", checkpoint.ConversationKey);
        Assert.Equal(clock.GetUtcNow(), checkpoint.RecordedAt);

        await Assert.ThrowsAsync<AgentHistorySnapshotTooLargeException>(() =>
            StoreHistoryAsync(history.Open(Partition, "order", "assistant", maxSnapshotBytes: 1))
        );
        await Assert.ThrowsAsync<AgentCheckpointTooLargeException>(() =>
            checkpoints
                .Open(Partition, "order", maxCheckpointBytes: 1, cancellationToken: Token)
                .CreateCheckpointAsync("session", value)
                .AsTask()
        );
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await Assert.ThrowsAsync<JsonException>(() =>
            AppendAsync(transcripts.Open(Partition, "order", maxPayloadBytes: 1), value)
        );
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var cancellation = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            checkpoints
                .Open(Partition, "order", cancellationToken: cancelled.Token)
                .RetrieveIndexAsync("session")
                .AsTask()
        );
        Assert.Equal(cancelled.Token, cancellation.CancellationToken);
    }

    private string _connection = "";

    private void Use(DbContextOptionsBuilder options) => Provider.Use(options, _connection);

    private async Task<ServiceProvider> ServicesAsync(
        Action<IServiceCollection> addContext,
        bool validate
    )
    {
        _connection = await Provider.CreateDatabaseAsync(Token);
        var services = new ServiceCollection();
        services.AddScoped<AdmittedPartition>();
        addContext(services);
        services.AddPartitionedRecordsSaveGuard<CoordinatedContext>(database => database.Partition);
        services.AddAgentHistory<CoordinatedContext>();
        services.AddAgentCheckpoints<CoordinatedContext>();
        services.AddConversationTranscript<CoordinatedContext>();

        var built = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = validate }
        );
        await using var scope = built.CreateAsyncScope();
        await scope
            .ServiceProvider.GetRequiredService<CoordinatedContext>()
            .Database.EnsureCreatedAsync(Token);
        return built;
    }

    private static AsyncServiceScope Operation(ServiceProvider services)
    {
        var scope = services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<AdmittedPartition>().Key = Partition;
        return scope;
    }

    private static Task WriteAsync(AsyncServiceScope scope, string record)
    {
        var services = scope.ServiceProvider;
        var value = JsonSerializer.SerializeToElement("value");
        return record switch
        {
            "history" => StoreHistoryAsync(
                services
                    .GetRequiredService<AgentHistory<CoordinatedContext>>()
                    .Open(Partition, "order", "assistant")
            ),
            "checkpoint" => services
                .GetRequiredService<AgentCheckpoints<CoordinatedContext>>()
                .Open(Partition, "order", cancellationToken: Token)
                .CreateCheckpointAsync("session", value)
                .AsTask(),
            _ => AppendAsync(
                services
                    .GetRequiredService<ConversationTranscripts<CoordinatedContext>>()
                    .Open(Partition, "order"),
                value
            ),
        };
    }

    private static Task<ConversationEntry> AppendAsync(
        EfConversationTranscript<CoordinatedContext> transcript,
        JsonElement value
    ) => transcript.AppendAsync(Guid.NewGuid(), "message", 1, value, DateTimeOffset.UtcNow, Token);

    // Calls the provider as a successful run does, without a model call.
    private static async Task StoreHistoryAsync(EfChatHistoryProvider<CoordinatedContext> history)
    {
        var agent = new ChatClientAgent(new RecordingClient());
        var session = await agent.CreateSessionAsync(Token);
#pragma warning disable MAAI001 // Native successful-invocation hook stores one snapshot directly.
        await history.InvokedAsync(
            new(
                agent,
                session,
                [new(ChatRole.User, "request")],
                [new(ChatRole.Assistant, "response")]
            ),
            Token
        );
#pragma warning restore MAAI001
    }

    private sealed class LastMessageReducer : IChatReducer
    {
        public Task<IEnumerable<ChatMessage>> ReduceAsync(
            IEnumerable<ChatMessage> messages,
            CancellationToken cancellationToken = default
        ) => Task.FromResult(messages.TakeLast(1));
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
