using Gloaming.StorageVerification.Postgres.StorageAuthoring;
using Gloaming.StorageVerification.StorageAuthoring;
using Microsoft.Extensions.DependencyInjection;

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

    // PostgreSQL compares quoted names exactly.
    private static readonly StringComparer NameComparer = StringComparer.Ordinal;

    // What each registration of an outbox role adds beside the role.
    internal static void AddOutbox<TStore>(IServiceCollection services, StorageTable table)
    {
        // Creating the verification checks the names, so an invalid table is not recorded.
        var verification = Outbox(table);
        MessagingStorageRules.BindOutboxTable<TStore>(services, table, NameComparer);

        services.AddKeyedSingleton<IStorageVerification>(typeof(TStore), verification);
    }

    // The same for an inbox role.
    internal static void AddInbox<TStore>(IServiceCollection services, StorageTable table)
    {
        var verification = Inbox(table);
        MessagingStorageRules.BindInboxTable<TStore>(services, table, NameComparer);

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
        MessagingStorageRules.BindDueIntentTable<TStore>(services, table, NameComparer, outbox);

        services.AddKeyedSingleton<IStorageVerification>(typeof(TStore), verification);
        if (outboxVerification is not null)
            services.AddKeyedSingleton<IStorageVerification>(typeof(TStore), outboxVerification);
    }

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
