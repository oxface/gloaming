using System.Collections.Concurrent;
using System.Text.Json;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.EntityFrameworkCore.Postgres;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Gloaming.Messaging.OutboxPostgres.IntegrationTests;

// Proofs that listen to every Gloaming.Messaging activity and instrument in the process run
// alone, so no other test's work reaches their listeners.
[CollectionDefinition("Outbox telemetry", DisableParallelization = true)]
public sealed class OutboxTelemetryProofs;

public sealed class OutboxConsumer(DbContextOptions<OutboxConsumer> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ConfigurePostgresOutbox("messages", "pending");
        var state = modelBuilder.Entity<BusinessState>();
        state.ToTable("business", "messages");
        state.HasKey(row => row.Id);
        state.Property(row => row.Version).IsConcurrencyToken();
    }
}

public sealed class BusinessState
{
    public Guid Id { get; set; }
    public int Version { get; set; }
    public int Amount { get; set; }
}

public sealed class RecordingPublisher : IMessagePublisher
{
    public ConcurrentQueue<OutgoingMessage> Messages { get; } = new();
    public Func<OutgoingMessage, CancellationToken, Task>? OnPublish { get; set; }

    public async Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken)
    {
        Messages.Enqueue(message);
        if (OnPublish is { } callback)
            await callback(message, cancellationToken);
    }
}

internal static class OutboxProof
{
    private static readonly int[] PayloadItems = [1, 2];
    internal static CancellationToken Token => TestContext.Current.CancellationToken;

    internal static OutboxConsumer Context(string connection) =>
        new(new DbContextOptionsBuilder<OutboxConsumer>().UseNpgsql(connection).Options);

    internal static OutgoingMessage Message(Guid? id = null) =>
        new(
            id ?? Guid.NewGuid(),
            "exports",
            "exports.render",
            2,
            JsonSerializer.SerializeToElement(
                new
                {
                    name = "résumé",
                    items = PayloadItems,
                    optional = (string?)null,
                }
            ),
            "tenant-alpha",
            "conversation",
            "cause"
        );

    internal static ContextDispatcher<OutboxConsumer> Dispatcher(
        OutboxConsumer context,
        RecordingPublisher publisher,
        TimeSpan? retry = null
    ) =>
        RegisteredDispatcher.Create(
            context,
            publisher,
            new(TimeSpan.FromSeconds(30), retry ?? TimeSpan.Zero)
        );

    internal static async Task<string> DatabaseAsync(PostgreSqlFixture postgres)
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        await using var setup = Context(connection);
        await setup.Database.EnsureCreatedAsync(Token);
        return connection;
    }

    internal static async Task<OutgoingMessage> EnqueueAsync(
        string connection,
        OutgoingMessage? message = null
    )
    {
        message ??= Message();
        await using var writer = Context(connection);
        await using var transaction = await writer.Database.BeginTransactionAsync(Token);
        await new PostgresOutbox<OutboxConsumer>(writer).EnqueueAsync(
            transaction.GetDbTransaction(),
            message,
            Token
        );
        await transaction.CommitAsync(Token);
        return message;
    }

    internal static async Task SqlAsync(string connection, string sql)
    {
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(Token);
        await using var command = new NpgsqlCommand(sql, database);
        await command.ExecuteNonQueryAsync(Token);
    }

    internal static Task ExpireAsync(string connection) =>
        SqlAsync(
            connection,
            "UPDATE messages.pending SET lease_until = clock_timestamp() - interval '1 second' WHERE lease_token IS NOT NULL"
        );
}

// Proofs that dispatch on a particular context and publisher instance resolve the dispatcher that
// AddPostgresOutboxDispatcher registers, the only way to construct it.
internal static class RegisteredDispatcher
{
    internal static ContextDispatcher<TDbContext> Create<TDbContext, TPublisher>(
        TDbContext database,
        TPublisher publisher,
        OutboxDispatchOptions options,
        IOutboxFailurePolicy<TDbContext>? failurePolicy = null,
        ILogger? logger = null
    )
        where TDbContext : DbContext
        where TPublisher : class, IMessagePublisher
    {
        var services = new ServiceCollection().AddSingleton(database).AddSingleton(publisher);
        if (failurePolicy is not null)
            services.AddSingleton(failurePolicy);
        if (logger is not null)
        {
            services
                .AddSingleton<ILoggerFactory>(new SingleLoggerFactory(logger))
                .AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        }

        services.AddPostgresOutboxDispatcher<TDbContext, TPublisher>(options);
        using var provider = services.BuildServiceProvider();
        return new(database, provider.GetRequiredService<IOutboxDispatcher<TDbContext>>());
    }

    private sealed class SingleLoggerFactory(ILogger logger) : ILoggerFactory
    {
        public ILogger CreateLogger(string categoryName) => logger;

        public void AddProvider(ILoggerProvider provider) { }

        public void Dispose() { }
    }
}

// The registered dispatcher bound to the context it was built from: each call dispatches on that
// context's connection, opening it through EF first, as the EF adapter's worker body does.
internal sealed class ContextDispatcher<TDbContext>(
    TDbContext database,
    IOutboxDispatcher<TDbContext> dispatcher
)
    where TDbContext : DbContext
{
    internal IOutboxDispatcher<TDbContext> Inner => dispatcher;

    internal async Task<OutboxDispatchResult> DispatchNextAsync(CancellationToken cancellationToken)
    {
        var connection = database.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
            await database.OpenDispatchConnectionAsync(cancellationToken);
        return await dispatcher.DispatchNextAsync(connection, cancellationToken);
    }
}
