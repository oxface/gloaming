using System.Data.Common;
using Gloaming.Messaging.EntityFrameworkCore.Postgres;
using Gloaming.Messaging.Postgres;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.EntityFrameworkCorePostgres.Tests;

// One DDL text of PostgresMessagingSchema, its mapping and its verification. A text that creates
// two tables uses both names.
internal sealed record MappedDdl(
    string Role,
    Func<StorageTable, StorageTable, string> Text,
    Action<ModelBuilder, StorageTable, StorageTable> Map,
    Func<DbConnection, StorageTable, StorageTable, CancellationToken, Task> Verify
)
{
    internal static IReadOnlyList<MappedDdl> All { get; } =
    [
        new(
            "outbox",
            (table, _) => PostgresMessagingSchema.CreateOutboxTableSql(table),
            (model, table, _) => model.ConfigurePostgresOutboxTable(table),
            (connection, table, _, token) =>
                PostgresMessagingSchema.VerifyOutboxTableAsync(connection, table, token)
        ),
        new(
            "inbox",
            (table, _) => PostgresMessagingSchema.CreateInboxTableSql(table),
            (model, table, _) => model.ConfigurePostgresInboxTable(table),
            (connection, table, _, token) =>
                PostgresMessagingSchema.VerifyInboxTableAsync(connection, table, token)
        ),
        new(
            "due intents",
            (table, _) => PostgresMessagingSchema.CreateDueIntentTableSql(table),
            (model, table, _) => model.ConfigurePostgresDueIntentTable(table),
            (connection, table, _, token) =>
                PostgresMessagingSchema.VerifyDueIntentTableAsync(connection, table, token)
        ),
        new(
            "contributions",
            PostgresMessagingSchema.CreateContributionTablesSql,
            (model, sets, contributions) =>
                model.ConfigurePostgresContributionTables(sets, contributions),
            PostgresMessagingSchema.VerifyContributionTablesAsync
        ),
        new(
            "recurring intents",
            (table, _) => PostgresMessagingSchema.CreateRecurringIntentTableSql(table),
            (model, table, _) => model.ConfigurePostgresRecurringIntentTable(table),
            (connection, table, _, token) =>
                PostgresMessagingSchema.VerifyRecurringIntentTableAsync(connection, table, token)
        ),
        new(
            "workflows",
            (table, _) => PostgresMessagingSchema.CreateWorkflowTableSql(table),
            (model, table, _) => model.ConfigurePostgresWorkflowTable(table),
            (connection, table, _, token) =>
                PostgresMessagingSchema.VerifyWorkflowTableAsync(connection, table, token)
        ),
    ];

    internal static MappedDdl Of(string role) => All.Single(ddl => ddl.Role == role);
}
