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

    // The processing step names this one index in a hint.
    internal static IStorageVerification Inbox(StorageTable table) =>
        Verification(
            "inbox",
            table,
            SqlServerMessagingSchema.CreateInboxTableSql(Expected),
            namedIndex: "ix_pending"
        );

    internal static IStorageVerification Workflow(StorageTable table) =>
        Verification("workflow", table, SqlServerMessagingSchema.CreateWorkflowTableSql(Expected));

    private static SqlServerTableVerification Verification(
        string capability,
        StorageTable table,
        string createExpectedSql,
        string? namedIndex = null
    )
    {
        SqlServerSql.Quote(table);
        return new(capability, table.Schema, table.Name, createExpectedSql, Expected.Name)
        {
            // A tenant application may require a tenant on every row.
            TightenableColumns = ["tenant_key"],
            NamedIndex = namedIndex,
        };
    }
}
