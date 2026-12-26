using System.Text.Json;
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

internal static class InboxProof
{
    internal static CancellationToken Token => TestContext.Current.CancellationToken;

    // The provided tables, created from the storage DDL after EnsureCreated.
    internal static StorageTable Inbox { get; } = new("receiver", "inbox");
    internal static StorageTable Outbox { get; } = new("receiver", "outbox");

    // The retention cutoff of the proofs that age receipts to 1 January 2020.
    internal static DateTimeOffset Cutoff { get; } = new(2020, 1, 2, 0, 0, 0, TimeSpan.Zero);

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
        services.AddPostgresInboxProcessor<InboxConsumer>(Inbox, TimeSpan.FromSeconds(10));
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
