using Gloaming.StorageVerification.SqlServer.StorageAuthoring;
using Gloaming.StorageVerification.StorageAuthoring;

namespace Gloaming.Messaging.SqlServer;

// The verification of each provided table against this version's DDL text.
internal static class SqlServerMessagingTables
{
    private static readonly StorageTable Expected = new(
        SqlServerTableVerification.ExpectedSchema,
        "#gloaming_expected_table"
    );

    internal static IStorageVerification Outbox(StorageTable table) =>
        Verification("outbox", table, SqlServerMessagingSchema.CreateOutboxTableSql(Expected));

    // The processing step names the first of these indexes in a hint, and retention the second.
    internal static IStorageVerification Inbox(StorageTable table) =>
        Verification(
            "inbox",
            table,
            SqlServerMessagingSchema.CreateInboxTableSql(Expected),
            "ix_pending",
            "ix_processed"
        );

    // The release names the first of these indexes in a hint, and retention the second.
    internal static IStorageVerification DueIntent(StorageTable table) =>
        Verification(
            "due-intent",
            table,
            SqlServerMessagingSchema.CreateDueIntentTableSql(Expected),
            "ix_pending",
            "ix_closed"
        );

    internal static IStorageVerification Workflow(StorageTable table) =>
        Verification("workflow", table, SqlServerMessagingSchema.CreateWorkflowTableSql(Expected));

    private static SqlServerTableVerification Verification(
        string capability,
        StorageTable table,
        string createExpectedSql,
        params string[] namedIndexes
    )
    {
        SqlServerSql.Quote(table);

        return new(capability, table.Schema, table.Name, createExpectedSql, Expected.Name)
        {
            // A tenant application may require a tenant on every row.
            TightenableColumns = ["tenant_key"],
            NamedIndexes = namedIndexes,
        };
    }
}
