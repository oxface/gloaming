using Gloaming.StorageVerification.Sqlite.StorageAuthoring;
using Gloaming.StorageVerification.StorageAuthoring;

namespace Gloaming.Messaging.Sqlite;

// The verification of each provided table against this version's DDL text.
internal static class SqliteMessagingTables
{
    private static readonly StorageTable Expected = new(
        SqliteTableVerification.ExpectedSchema,
        "gloaming_expected_table"
    );
    private static readonly StorageTable ExpectedSets = new(
        SqliteTableVerification.ExpectedSchema,
        "gloaming_expected_sets"
    );

    internal static IStorageVerification Outbox(StorageTable table) =>
        Verification("outbox", table, SqliteMessagingSchema.CreateOutboxTableSql(Expected));

    internal static IStorageVerification Inbox(StorageTable table) =>
        Verification("inbox", table, SqliteMessagingSchema.CreateInboxTableSql(Expected));

    internal static IStorageVerification DueIntent(StorageTable table) =>
        Verification("due-intent", table, SqliteMessagingSchema.CreateDueIntentTableSql(Expected));

    internal static IStorageVerification RecurringIntent(StorageTable table) =>
        Verification(
            "recurring-intent",
            table,
            SqliteMessagingSchema.CreateRecurringIntentTableSql(Expected)
        );

    internal static IStorageVerification Workflow(StorageTable table) =>
        Verification("workflow", table, SqliteMessagingSchema.CreateWorkflowTableSql(Expected));

    // The contributions reference the sets, so both comparisons create both temporary tables.
    internal static IStorageVerification[] ContributionPair(
        StorageTable sets,
        StorageTable contributions
    )
    {
        SqliteSql.QuotePair(sets, contributions);

        string sql = SqliteMessagingSchema.CreateContributionTablesSql(ExpectedSets, Expected);
        return
        [
            new SqliteTableVerification(
                "contribution-set",
                sets.Schema,
                sets.Name,
                sql,
                ExpectedSets.Name
            ),
            new SqliteTableVerification(
                "contribution",
                contributions.Schema,
                contributions.Name,
                sql,
                Expected.Name
            )
            {
                ReferencedTable = sets.Name,
            },
        ];
    }

    private static SqliteTableVerification Verification(
        string capability,
        StorageTable table,
        string createExpectedSql
    )
    {
        ArgumentNullException.ThrowIfNull(table);

        return new(capability, table.Schema, table.Name, createExpectedSql, Expected.Name)
        {
            // A tenant application may require a tenant on every row.
            TightenableColumns = ["tenant_key"],
        };
    }
}
