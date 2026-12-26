using System.Data.Common;
using Gloaming.Messaging.EntityFrameworkCore.Postgres;
using Gloaming.Messaging.MappingBehaviour;
using Gloaming.Messaging.Postgres;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.EntityFrameworkCorePostgres.Tests;

internal sealed class PostgresMappedTableHarness(PostgreSqlFixture postgres)
    : MappedTableHarness(new PostgreSqlDatabase(postgres))
{
    public override string Schema => "app";

    public override IReadOnlyList<MappedDdl> Tables =>
        [
            new(
                MappedDdl.Outbox,
                PostgresMessagingSchema.CreateOutboxTableSql,
                PostgresMessagingModelBuilderExtensions.ConfigurePostgresOutboxTable,
                PostgresMessagingSchema.VerifyOutboxTableAsync
            ),
            new(
                MappedDdl.Inbox,
                PostgresMessagingSchema.CreateInboxTableSql,
                PostgresMessagingModelBuilderExtensions.ConfigurePostgresInboxTable,
                PostgresMessagingSchema.VerifyInboxTableAsync
            ),
            new(
                MappedDdl.DueIntents,
                PostgresMessagingSchema.CreateDueIntentTableSql,
                PostgresMessagingModelBuilderExtensions.ConfigurePostgresDueIntentTable,
                PostgresMessagingSchema.VerifyDueIntentTableAsync
            ),
            new(
                MappedDdl.Contributions,
                PostgresMessagingSchema.CreateContributionTablesSql,
                (model, sets, contributions) =>
                    model.ConfigurePostgresContributionTables(sets, contributions),
                PostgresMessagingSchema.VerifyContributionTablesAsync
            ),
            new(
                MappedDdl.RecurringIntents,
                PostgresMessagingSchema.CreateRecurringIntentTableSql,
                PostgresMessagingModelBuilderExtensions.ConfigurePostgresRecurringIntentTable,
                PostgresMessagingSchema.VerifyRecurringIntentTableAsync
            ),
            new(
                MappedDdl.Workflows,
                PostgresMessagingSchema.CreateWorkflowTableSql,
                PostgresMessagingModelBuilderExtensions.ConfigurePostgresWorkflowTable,
                PostgresMessagingSchema.VerifyWorkflowTableAsync
            ),
        ];

    // A name of 63 bytes shortens every key and index name, and gives two inbox indexes the same
    // one.
    public override IReadOnlyList<string> TableNames =>
        ["Work \"in\" progress", string.Concat(Enumerable.Repeat("é", 31)) + "w"];

    // PostgreSQL would cut a name of 64 bytes.
    public override IReadOnlyList<StorageTable> RejectedTables =>
        [new(new('é', 32), "work"), new(Schema, new('é', 32))];

    public override Task<IReadOnlyList<string>> CatalogAsync(
        DbConnection connection,
        CancellationToken cancellationToken
    ) => RowsAsync(connection, CatalogSql, cancellationToken);

    // Each as PostgreSQL prints it.
    private const string CatalogSql = """
        SELECT concat_ws(' ', 'relation', c.relkind, c.relname, c.relpersistence, c.reloptions)
        FROM pg_class c WHERE c.relnamespace = 'app'::regnamespace
        UNION ALL
        SELECT concat_ws(' ', 'column', c.relname, a.attname, format_type(a.atttypid, a.atttypmod),
            l.collname, a.attnotnull, pg_get_expr(d.adbin, d.adrelid), a.attidentity,
            a.attgenerated)
        FROM pg_class c
        JOIN pg_attribute a ON a.attrelid = c.oid AND a.attnum > 0
        LEFT JOIN pg_collation l ON l.oid = a.attcollation
        LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
        WHERE c.relnamespace = 'app'::regnamespace AND c.relkind = 'r'
        UNION ALL
        SELECT concat_ws(' ', 'constraint', k.conrelid::regclass, k.conname,
            pg_get_constraintdef(k.oid))
        FROM pg_constraint k WHERE k.connamespace = 'app'::regnamespace
        UNION ALL
        SELECT concat_ws(' ', 'index', pg_get_indexdef(i.indexrelid))
        FROM pg_index i JOIN pg_class c ON c.oid = i.indrelid
        WHERE c.relnamespace = 'app'::regnamespace
        """;
}
