using Gloaming.Messaging.Postgres;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Gloaming.Messaging.TestSupport;

// Creates provided outbox, inbox and due-intent tables from the storage package's DDL, as a consumer's own
// migration would. EF models in the proofs no longer map these tables.
public static class MessagingTables
{
    public static Task CreateOutboxAsync(
        string connection,
        StorageTable table,
        CancellationToken cancellationToken
    ) =>
        RunAsync(
            connection,
            table,
            PostgresMessagingSchema.CreateOutboxTableSql(table),
            cancellationToken
        );

    public static Task CreateInboxAsync(
        string connection,
        StorageTable table,
        CancellationToken cancellationToken
    ) =>
        RunAsync(
            connection,
            table,
            PostgresMessagingSchema.CreateInboxTableSql(table),
            cancellationToken
        );

    public static Task CreateOutboxAsync(
        this DbContext database,
        StorageTable table,
        CancellationToken cancellationToken
    ) =>
        CreateOutboxAsync(
            database.Database.GetConnectionString()
                ?? throw new InvalidOperationException("The context has no connection string."),
            table,
            cancellationToken
        );

    public static Task CreateInboxAsync(
        this DbContext database,
        StorageTable table,
        CancellationToken cancellationToken
    ) =>
        CreateInboxAsync(
            database.Database.GetConnectionString()
                ?? throw new InvalidOperationException("The context has no connection string."),
            table,
            cancellationToken
        );

    public static Task CreateDueIntentsAsync(
        this DbContext database,
        StorageTable table,
        CancellationToken cancellationToken
    ) =>
        RunAsync(
            database.Database.GetConnectionString()
                ?? throw new InvalidOperationException("The context has no connection string."),
            table,
            PostgresMessagingSchema.CreateDueIntentTableSql(table),
            cancellationToken
        );

    private static async Task RunAsync(
        string connection,
        StorageTable table,
        string ddl,
        CancellationToken cancellationToken
    )
    {
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(cancellationToken);
        await using (var schema = new NpgsqlCommand())
        {
            using var builder = new NpgsqlCommandBuilder();
            schema.Connection = database;
            schema.CommandText =
                "CREATE SCHEMA IF NOT EXISTS " + builder.QuoteIdentifier(table.Schema);
            await schema.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var command = new NpgsqlCommand(ddl, database);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
