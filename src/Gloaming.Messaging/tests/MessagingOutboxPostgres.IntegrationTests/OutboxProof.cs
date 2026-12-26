using System.Data.Common;
using System.Text.Json;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using IsolationLevel = System.Data.IsolationLevel;

namespace Gloaming.Messaging.OutboxPostgres.IntegrationTests;

internal static class OutboxProof
{
    private static readonly int[] PayloadItems = [1, 2];

    // The outbox table each proof database creates from the storage DDL.
    internal static readonly StorageTable Table = new("messages", "pending");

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
            new() { LeaseDuration = TimeSpan.FromSeconds(30), RetryDelay = retry ?? TimeSpan.Zero }
        );

    internal static async Task<string> DatabaseAsync(PostgreSqlFixture postgres)
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        await using var setup = Context(connection);
        await setup.Database.EnsureCreatedAsync(Token);
        await setup.CreateOutboxAsync(Table, Token);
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
        await new PostgresOutbox<OutboxConsumer>(Table).EnqueueAsync(
            transaction.GetDbTransaction(),
            message,
            Token
        );
        await transaction.CommitAsync(Token);
        return message;
    }

    // Reads one route's backlog in its own ReadCommitted transaction begun through the context.
    internal static Task<OutboxBacklogSnapshot> ReadBacklogAsync(
        this OutboxConsumer database,
        string routeKey,
        CancellationToken cancellationToken
    ) =>
        database.ReadCommittedAsync(
            transaction =>
                PostgresOutboxDiagnostics.ReadBacklogAsync(
                    transaction,
                    Table,
                    routeKey,
                    cancellationToken
                ),
            cancellationToken
        );

    // Deletes one retention batch in its own ReadCommitted transaction begun through the
    // context, which commits when the batch returns.
    internal static Task<int> DeleteCompletedBatchAsync(
        this OutboxConsumer database,
        string routeKey,
        DateTimeOffset completedBefore,
        int batchSize,
        CancellationToken cancellationToken
    ) =>
        database.ReadCommittedAsync(
            transaction =>
                PostgresOutboxRetention.DeleteCompletedBatchAsync(
                    transaction,
                    Table,
                    routeKey,
                    completedBefore,
                    batchSize,
                    cancellationToken
                ),
            cancellationToken
        );

    private static async Task<T> ReadCommittedAsync<T>(
        this OutboxConsumer database,
        Func<DbTransaction, Task<T>> operation,
        CancellationToken cancellationToken
    )
    {
        await using var transaction = await database.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
        var result = await operation(transaction.GetDbTransaction());
        await transaction.CommitAsync(cancellationToken);
        return result;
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

    // Replaces the token as a successor's claim would, without its Attempts and Revision
    // increments. The replacement lease has already ended, so the next dispatcher can claim the row.
    internal static Task SupersedeAsync(string connection) =>
        SqlAsync(
            connection,
            "UPDATE messages.pending SET lease_token = gen_random_uuid(), lease_until = clock_timestamp() - interval '1 second' WHERE lease_token IS NOT NULL"
        );
}
