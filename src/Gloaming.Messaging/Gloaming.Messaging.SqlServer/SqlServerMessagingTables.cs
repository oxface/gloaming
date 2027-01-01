using Gloaming.StorageVerification.SqlServer.StorageAuthoring;
using Gloaming.StorageVerification.StorageAuthoring;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.SqlServer;

// The verification of each provided table against this version's DDL text.
internal static class SqlServerMessagingTables
{
    private static readonly StorageTable Expected = new(
        SqlServerTableVerification.ExpectedSchema,
        "#gloaming_expected_table"
    );

    // The expected contributions' set table, which the same text creates.
    private static readonly StorageTable ExpectedSets = new(
        SqlServerTableVerification.ExpectedSchema,
        "#gloaming_expected_sets"
    );

    // What each registration of an outbox role adds beside the role.
    internal static void AddOutbox<TStore>(IServiceCollection services, StorageTable table)
    {
        // Creating the verification checks the names, so an invalid table is not recorded.
        var verification = Outbox(table);
        MessagingStorageRules.BindOutboxTable<TStore>(
            services,
            table,
            SqlServerNameComparer.Instance
        );

        services.AddKeyedSingleton<IStorageVerification>(typeof(TStore), verification);
    }

    // The same for an inbox role.
    internal static void AddInbox<TStore>(IServiceCollection services, StorageTable table)
    {
        var verification = Inbox(table);
        MessagingStorageRules.BindInboxTable<TStore>(
            services,
            table,
            SqlServerNameComparer.Instance
        );

        services.AddKeyedSingleton<IStorageVerification>(typeof(TStore), verification);
    }

    // The same for a due-intent role, with the outbox table that the due intents also name.
    internal static void AddDueIntents<TStore>(
        IServiceCollection services,
        StorageTable table,
        StorageTable? outbox = null
    )
    {
        var verification = DueIntent(table);
        var outboxVerification = outbox is null ? null : Outbox(outbox);
        MessagingStorageRules.BindDueIntentTable<TStore>(
            services,
            table,
            SqlServerNameComparer.Instance,
            outbox
        );

        services.AddKeyedSingleton<IStorageVerification>(typeof(TStore), verification);
        if (outboxVerification is not null)
            services.AddKeyedSingleton<IStorageVerification>(typeof(TStore), outboxVerification);
    }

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

    internal static IStorageVerification RecurringIntent(StorageTable table) =>
        Verification(
            "recurring-intent",
            table,
            SqlServerMessagingSchema.CreateRecurringIntentTableSql(Expected)
        );

    internal static IStorageVerification Workflow(StorageTable table) =>
        Verification("workflow", table, SqlServerMessagingSchema.CreateWorkflowTableSql(Expected));

    // One text creates both tables, so both comparisons create both temporary tables.
    internal static IStorageVerification[] ContributionPair(
        StorageTable sets,
        StorageTable contributions
    )
    {
        SqlServerSql.QuotePair(sets, contributions);

        string sql = SqlServerMessagingSchema.CreateContributionTablesSql(ExpectedSets, Expected);
        return
        [
            new SqlServerTableVerification(
                "contribution-set",
                sets.Schema,
                sets.Name,
                sql,
                ExpectedSets.Name
            ),
            new SqlServerTableVerification(
                "contribution",
                contributions.Schema,
                contributions.Name,
                sql,
                Expected.Name
            )
            {
                ForeignKeyColumns = ["scope_key", "work_id", "generation_id"],
                ReferencedSchema = sets.Schema,
                ReferencedTable = sets.Name,
            },
        ];
    }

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
