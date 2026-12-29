using Gloaming.StorageVerification.Postgres.StorageAuthoring;
using Gloaming.StorageVerification.StorageAuthoring;

namespace Gloaming.Messaging.Postgres;

// The verification of each provided table against this version's DDL text.
internal static class PostgresMessagingTables
{
    private static readonly StorageTable Expected = new(
        PostgresTableVerification.ExpectedSchema,
        "gloaming_expected_table"
    );
    private static readonly StorageTable ExpectedSets = new(
        PostgresTableVerification.ExpectedSchema,
        "gloaming_expected_sets"
    );

    internal static IStorageVerification Outbox(StorageTable table) =>
        Verification("outbox", table, PostgresMessagingSchema.CreateOutboxTableSql(Expected));

    internal static IStorageVerification Inbox(StorageTable table) =>
        Verification("inbox", table, PostgresMessagingSchema.CreateInboxTableSql(Expected));

    internal static IStorageVerification DueIntent(StorageTable table) =>
        Verification(
            "due-intent",
            table,
            PostgresMessagingSchema.CreateDueIntentTableSql(Expected)
        );

    internal static IStorageVerification RecurringIntent(StorageTable table) =>
        Verification(
            "recurring-intent",
            table,
            PostgresMessagingSchema.CreateRecurringIntentTableSql(Expected)
        );

    internal static IStorageVerification Workflow(StorageTable table) =>
        Verification("workflow", table, PostgresMessagingSchema.CreateWorkflowTableSql(Expected));

    // The contributions reference the sets, so both comparisons create both temporary tables.
    internal static IStorageVerification[] ContributionPair(
        StorageTable sets,
        StorageTable contributions
    )
    {
        PostgresSql.QuotePair(sets, contributions);

        string sql = PostgresMessagingSchema.CreateContributionTablesSql(ExpectedSets, Expected);
        return
        [
            new PostgresTableVerification(
                "contribution-set",
                sets.Schema,
                sets.Name,
                sql,
                ExpectedSets.Name
            ),
            new PostgresTableVerification(
                "contribution",
                contributions.Schema,
                contributions.Name,
                sql,
                Expected.Name
            )
            {
                ReferencedSchema = sets.Schema,
                ReferencedTable = sets.Name,
            },
        ];
    }

    private static PostgresTableVerification Verification(
        string capability,
        StorageTable table,
        string createExpectedSql
    )
    {
        PostgresSql.Quote(table);

        return new(capability, table.Schema, table.Name, createExpectedSql, Expected.Name)
        {
            // A tenant application may require a tenant on every row.
            TightenableColumns = ["tenant_key"],
        };
    }
}
