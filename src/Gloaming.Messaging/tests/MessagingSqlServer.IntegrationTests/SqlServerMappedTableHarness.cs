using System.Data.Common;
using Gloaming.Messaging.EntityFrameworkCore.SqlServer;
using Gloaming.Messaging.MappingBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

internal sealed class SqlServerMappedTableHarness(SqlServerFixture sqlServer)
    : MappedTableHarness(new SqlServerDatabase(sqlServer))
{
    public override string Schema => "app";

    public override IReadOnlyList<MappedDdl> Tables =>
        [
            new(
                MappedDdl.Outbox,
                SqlServerMessagingSchema.CreateOutboxTableSql,
                SqlServerMessagingModelBuilderExtensions.ConfigureSqlServerOutboxTable,
                SqlServerMessagingSchema.VerifyOutboxTableAsync
            ),
            new(
                MappedDdl.Inbox,
                SqlServerMessagingSchema.CreateInboxTableSql,
                SqlServerMessagingModelBuilderExtensions.ConfigureSqlServerInboxTable,
                SqlServerMessagingSchema.VerifyInboxTableAsync
            ),
            new(
                MappedDdl.DueIntents,
                SqlServerMessagingSchema.CreateDueIntentTableSql,
                SqlServerMessagingModelBuilderExtensions.ConfigureSqlServerDueIntentTable,
                SqlServerMessagingSchema.VerifyDueIntentTableAsync
            ),
            new(
                MappedDdl.Contributions,
                SqlServerMessagingSchema.CreateContributionTablesSql,
                (model, sets, contributions) =>
                    model.ConfigureSqlServerContributionTables(sets, contributions),
                SqlServerMessagingSchema.VerifyContributionTablesAsync
            ),
            new(
                MappedDdl.RecurringIntents,
                SqlServerMessagingSchema.CreateRecurringIntentTableSql,
                SqlServerMessagingModelBuilderExtensions.ConfigureSqlServerRecurringIntentTable,
                SqlServerMessagingSchema.VerifyRecurringIntentTableAsync
            ),
            new(
                MappedDdl.Workflows,
                SqlServerMessagingSchema.CreateWorkflowTableSql,
                SqlServerMessagingModelBuilderExtensions.ConfigureSqlServerWorkflowTable,
                SqlServerMessagingSchema.VerifyWorkflowTableAsync
            ),
        ];

    // The first name has brackets and reads like a part of the DDL text. A name of 128 UTF-16 code
    // units is cut in every constraint's name, in some between the two code units of one character.
    public override IReadOnlyList<string> TableNames =>
        [
            "Work [in] CONSTRAINT ck_*_x progress",
            "w" + string.Concat(Enumerable.Repeat("😀", 63)) + "w",
        ];

    // SQL Server refuses a name of 129 UTF-16 code units, and keeps no table under a name that
    // starts with #.
    public override IReadOnlyList<StorageTable> RejectedTables =>
        [new(new('w', 129), "work"), new(Schema, new('w', 129)), new(Schema, "#work")];

    public override void ConfigureEveryProperty(ModelBuilder model) =>
        model.UseNamedDefaultConstraints();

    public override Task<IReadOnlyList<string>> CatalogAsync(
        DbConnection connection,
        CancellationToken cancellationToken
    ) => RowsAsync(connection, CatalogSql, cancellationToken);

    // The connection owns its database, so SQL Server shows it the text of every definition.
    private const string CatalogSql = """
        SELECT 'table', t.name, t.temporal_type, t.is_memory_optimized, t.lock_escalation_desc
        FROM sys.tables t WHERE t.schema_id = SCHEMA_ID('app');

        SELECT 'column', t.name, c.name, y.name, c.max_length, c.precision, c.scale, c.collation_name,
            c.is_nullable, c.is_identity, c.is_computed, c.is_sparse, c.is_rowguidcol,
            c.is_ansi_padded, c.is_masked, c.generated_always_type
        FROM sys.tables t
        JOIN sys.columns c ON c.object_id = t.object_id
        JOIN sys.types y ON y.user_type_id = c.user_type_id
        WHERE t.schema_id = SCHEMA_ID('app');

        SELECT 'default', COL_NAME(d.parent_object_id, d.parent_column_id), d.name, d.is_system_named,
            d.definition
        FROM sys.default_constraints d WHERE d.schema_id = SCHEMA_ID('app');

        SELECT 'check', k.name, k.is_system_named, k.is_disabled, k.is_not_trusted, k.definition
        FROM sys.check_constraints k WHERE k.schema_id = SCHEMA_ID('app');

        SELECT 'key', k.name, k.type, k.is_system_named
        FROM sys.key_constraints k WHERE k.schema_id = SCHEMA_ID('app');

        SELECT 'foreign key', k.name, k.is_system_named, k.is_disabled, k.is_not_trusted,
            k.is_not_for_replication, k.delete_referential_action_desc, k.update_referential_action_desc,
            OBJECT_NAME(k.referenced_object_id),
            (SELECT STRING_AGG(CONCAT_WS(' ', CAST(COL_NAME(x.parent_object_id, x.parent_column_id) AS nvarchar(max)),
                    COL_NAME(x.referenced_object_id, x.referenced_column_id)), ', ')
                WITHIN GROUP (ORDER BY x.constraint_column_id)
                FROM sys.foreign_key_columns x WHERE x.constraint_object_id = k.object_id)
        FROM sys.foreign_keys k WHERE k.schema_id = SCHEMA_ID('app');

        SELECT 'index', i.name, i.type_desc, i.is_unique, i.is_primary_key, i.is_unique_constraint,
            i.ignore_dup_key, i.fill_factor, i.is_padded, i.is_disabled, i.allow_row_locks,
            i.allow_page_locks, i.optimize_for_sequential_key, p.data_compression_desc,
            i.filter_definition,
            (SELECT STRING_AGG(CONCAT_WS(' ', CAST(COL_NAME(x.object_id, x.column_id) AS nvarchar(max)),
                    x.is_descending_key, x.is_included_column), ', ')
                WITHIN GROUP (ORDER BY x.index_column_id)
                FROM sys.index_columns x WHERE x.object_id = i.object_id AND x.index_id = i.index_id)
        FROM sys.tables t
        JOIN sys.indexes i ON i.object_id = t.object_id
        JOIN sys.partitions p ON p.object_id = i.object_id AND p.index_id = i.index_id
        WHERE t.schema_id = SCHEMA_ID('app');
        """;
}
