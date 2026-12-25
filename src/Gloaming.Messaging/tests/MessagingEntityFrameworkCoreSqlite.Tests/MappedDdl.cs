using System.Data.Common;
using Gloaming.Messaging.EntityFrameworkCore.Sqlite;
using Gloaming.Messaging.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.EntityFrameworkCoreSqlite.Tests;

// One DDL text of SqliteMessagingSchema, its mapping and its verification. A text that creates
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
            (table, _) => SqliteMessagingSchema.CreateOutboxTableSql(table),
            (model, table, _) => model.ConfigureSqliteOutboxTable(table),
            (connection, table, _, token) =>
                SqliteMessagingSchema.VerifyOutboxTableAsync(connection, table, token)
        ),
        new(
            "inbox",
            (table, _) => SqliteMessagingSchema.CreateInboxTableSql(table),
            (model, table, _) => model.ConfigureSqliteInboxTable(table),
            (connection, table, _, token) =>
                SqliteMessagingSchema.VerifyInboxTableAsync(connection, table, token)
        ),
        new(
            "due intents",
            (table, _) => SqliteMessagingSchema.CreateDueIntentTableSql(table),
            (model, table, _) => model.ConfigureSqliteDueIntentTable(table),
            (connection, table, _, token) =>
                SqliteMessagingSchema.VerifyDueIntentTableAsync(connection, table, token)
        ),
        new(
            "contributions",
            SqliteMessagingSchema.CreateContributionTablesSql,
            (model, sets, contributions) =>
                model.ConfigureSqliteContributionTables(sets, contributions),
            SqliteMessagingSchema.VerifyContributionTablesAsync
        ),
        new(
            "recurring intents",
            (table, _) => SqliteMessagingSchema.CreateRecurringIntentTableSql(table),
            (model, table, _) => model.ConfigureSqliteRecurringIntentTable(table),
            (connection, table, _, token) =>
                SqliteMessagingSchema.VerifyRecurringIntentTableAsync(connection, table, token)
        ),
        new(
            "workflows",
            (table, _) => SqliteMessagingSchema.CreateWorkflowTableSql(table),
            (model, table, _) => model.ConfigureSqliteWorkflowTable(table),
            (connection, table, _, token) =>
                SqliteMessagingSchema.VerifyWorkflowTableAsync(connection, table, token)
        ),
    ];

    internal static MappedDdl Of(string role) => All.Single(ddl => ddl.Role == role);
}
