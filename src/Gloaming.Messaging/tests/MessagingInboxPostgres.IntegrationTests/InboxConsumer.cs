using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.Json;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Gloaming.Messaging.InboxPostgres.IntegrationTests;

public sealed class InboxConsumer(DbContextOptions<InboxConsumer> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.MapInboxRows(InboxProof.Inbox.Schema, InboxProof.Inbox.Name);
        modelBuilder.MapOutboxRows(InboxProof.Outbox.Schema, InboxProof.Outbox.Name);
        modelBuilder.Entity<HandledItem>().ToTable("handled", "receiver").HasKey(row => row.Id);
        modelBuilder.Entity<SharedState>().ToTable("state", "receiver").HasKey(row => row.Id);
        modelBuilder.Entity<SharedState>().Property(row => row.Version).IsConcurrencyToken();
    }
}

public sealed class HandledItem
{
    public Guid Id { get; set; }
    public int Value { get; set; }
}

public sealed class SharedState
{
    public Guid Id { get; set; }
    public int Version { get; set; }
    public int Value { get; set; }
}

public sealed class HandlerScenario
{
    public Func<InboxConsumer, IncomingMessage, CancellationToken, Task>? OnHandle { get; set; }
    public ConcurrentQueue<Guid> Contexts { get; } = new();
    public bool Reply { get; set; }
}

// The failure policy a test supplies: retries twice, then dead-letters, unless replaced.
public sealed class FailureScenario
{
    public Func<InboxFailure, InboxFailureDecision> Decide { get; set; } =
        failure =>
            failure.FailuresSinceRedrive < 2
                ? new InboxFailureDecision.RetryAfter(TimeSpan.FromSeconds(10), "temporary")
                : new InboxFailureDecision.DeadLetter("review");
}

public sealed class ScenarioPolicy(FailureScenario scenario) : IInboxFailurePolicy<InboxConsumer>
{
    public InboxFailureDecision Decide(InboxFailure failure) => scenario.Decide(failure);
}

public sealed class LocalHandler(
    InboxConsumer database,
    HandlerScenario scenario,
    IOutbox<InboxConsumer> outbox
) : EfInboxHandler<InboxConsumer>(database)
{
    protected override async Task HandleAsync(
        IncomingMessage message,
        DbTransaction transaction,
        CancellationToken cancellationToken
    )
    {
        scenario.Contexts.Enqueue(Database.ContextId.InstanceId);
        if (scenario.OnHandle is { } callback)
            await callback(Database, message, cancellationToken);
        else
            Database.Add(new HandledItem { Id = message.MessageId, Value = 7 });
        if (scenario.Reply)
            await outbox.EnqueueAsync(
                transaction,
                OutgoingMessage.FromPayload(
                    Guid.NewGuid(),
                    "replies",
                    "handled",
                    1,
                    new { message.MessageId },
                    new JsonSerializerOptions(),
                    message.TenantKey,
                    message.CorrelationId,
                    message.MessageId.ToString()
                ),
                cancellationToken
            );
    }
}

internal static class InboxProof
{
    internal static CancellationToken Token => TestContext.Current.CancellationToken;

    // The provided tables, created from the storage DDL after EnsureCreated.
    internal static StorageTable Inbox { get; } = new("receiver", "inbox");
    internal static StorageTable Outbox { get; } = new("receiver", "outbox");

    internal static InboxConsumer Context(string connection) =>
        new(new DbContextOptionsBuilder<InboxConsumer>().UseNpgsql(connection).Options);

    internal static IncomingMessage Message(
        Guid? id = null,
        string json = "{\"value\":1}",
        string producer = "exports"
    )
    {
        using var document = JsonDocument.Parse(json);
        return new(
            id ?? Guid.NewGuid(),
            producer,
            "exports.render",
            1,
            document.RootElement,
            "alpha",
            "conversation",
            "parent"
        );
    }

    internal static ServiceCollection Services(string connection, HandlerScenario? scenario = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(scenario ?? new HandlerScenario());
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddDbContext<InboxConsumer>(options => options.UseNpgsql(connection));
        services.AddPostgresInbox<InboxConsumer>(Inbox);
        services.AddPostgresOutbox<InboxConsumer>(Outbox);
        services.AddPostgresInboxProcessor<InboxConsumer>(Inbox, new(TimeSpan.FromSeconds(10)));
        services.AddInboxHandler<InboxConsumer, LocalHandler>("render");
        return services;
    }

    internal static ServiceProvider Provider(string connection, HandlerScenario? scenario = null) =>
        Services(connection, scenario)
            .BuildServiceProvider(
                new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
            );

    internal static async Task<string> DatabaseAsync(PostgreSqlFixture fixture)
    {
        string connection = await fixture.CreateDatabaseAsync(Token);
        await using var database = Context(connection);
        await database.Database.EnsureCreatedAsync(Token);
        await database.CreateInboxAsync(Inbox, Token);
        await database.CreateOutboxAsync(Outbox, Token);
        return connection;
    }

    // One retention batch in its own committed ReadCommitted transaction begun through the
    // context, as a maintenance job would run it.
    internal static async Task<int> DeleteProcessedAsync(
        this DbContext database,
        string subscriptionKey,
        string producerKey,
        DateTimeOffset processedBefore,
        int batchSize,
        CancellationToken cancellationToken
    )
    {
        await using var transaction = await database.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.ReadCommitted,
            cancellationToken
        );
        int deleted = await PostgresInboxRetention.DeleteProcessedBatchAsync(
            transaction.GetDbTransaction(),
            Inbox,
            subscriptionKey,
            producerKey,
            processedBefore,
            batchSize,
            cancellationToken
        );
        await transaction.CommitAsync(cancellationToken);
        return deleted;
    }

    internal static async Task<InboxReceiveResult> ReceiveAsync(
        ServiceProvider provider,
        IncomingMessage message,
        string subscription = "render",
        bool commit = true
    )
    {
        await using var scope = provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<InboxConsumer>();
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var result = await scope
            .ServiceProvider.GetRequiredService<IInbox<InboxConsumer>>()
            .ReceiveAsync(transaction.GetDbTransaction(), subscription, message, Token);
        if (commit)
            await transaction.CommitAsync(Token);
        return result;
    }

    internal static async Task<InboxProcessingResult> ProcessAsync(
        ServiceProvider provider,
        CancellationToken? token = null,
        string subscription = "render"
    )
    {
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.ProcessNextAsync<InboxConsumer>(
            subscription,
            token ?? Token
        );
    }

    internal static async Task SqlAsync(string connection, string sql)
    {
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(Token);
        await using var command = new NpgsqlCommand(sql, database);
        await command.ExecuteNonQueryAsync(Token);
    }

    // The connection of a proof role, which every proof creates with the password 'proof'.
    internal static string RoleConnection(string connection, string role) =>
        new NpgsqlConnectionStringBuilder(connection)
        {
            Username = role,
            Password = "proof",
        }.ConnectionString;

    internal static Task ReadyAsync(string connection) =>
        SqlAsync(
            connection,
            "UPDATE receiver.inbox SET available_at = clock_timestamp() - interval '1 second' WHERE processed_at IS NULL"
        );

    internal static async Task WaitAsync(Func<Task<bool>> condition)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (!await condition().WaitAsync(timeout.Token))
            await Task.Delay(10, timeout.Token);
    }

    // Waits until at least `count` backends of this proof database wait for a lock, optionally
    // of one application or one wait event (advisory, transactionid, tuple). Observing the wait
    // proves the race rather than guessing it from a sleep. Each poll uses a fresh connection, so
    // PostgreSQL does not keep an old statistics snapshot.
    internal static Task AwaitBlockedAsync(
        string connection,
        int count = 1,
        string? applicationName = null,
        string? waitEvent = null
    ) =>
        WaitAsync(async () =>
        {
            await using var observer = new NpgsqlConnection(connection);
            await observer.OpenAsync(Token);
            await using var command = new NpgsqlCommand(
                """
                SELECT count(*) FROM pg_stat_activity
                WHERE datname = current_database() AND wait_event_type = 'Lock'
                  AND (@name IS NULL OR application_name = @name)
                  AND (@event IS NULL OR wait_event = @event)
                """,
                observer
            );
            command.Parameters.AddWithValue(
                "name",
                NpgsqlTypes.NpgsqlDbType.Text,
                (object?)applicationName ?? DBNull.Value
            );
            command.Parameters.AddWithValue(
                "event",
                NpgsqlTypes.NpgsqlDbType.Text,
                (object?)waitEvent ?? DBNull.Value
            );
            return (long)(await command.ExecuteScalarAsync(Token))! >= count;
        });

    // A handler that saves a business row and enqueues a reply in the delivery's transaction,
    // then fails, so a test can show that failure accounting rolls back both.
    internal static Func<InboxConsumer, IncomingMessage, CancellationToken, Task> SaveThenFail(
        Exception? failure = null
    ) =>
        async (database, message, token) =>
        {
            database.Add(new HandledItem { Id = message.MessageId, Value = 7 });
            await new PostgresOutbox<InboxConsumer>(Outbox).EnqueueAsync(
                database.Database.CurrentTransaction!.GetDbTransaction(),
                OutgoingMessage.FromPayload(
                    Guid.NewGuid(),
                    "replies",
                    "handled",
                    1,
                    new { message.MessageId },
                    new JsonSerializerOptions()
                ),
                token
            );
            await database.SaveChangesAsync(token);
            throw failure
                ?? new IOException("private handler details must not become a durable code");
        };
}
