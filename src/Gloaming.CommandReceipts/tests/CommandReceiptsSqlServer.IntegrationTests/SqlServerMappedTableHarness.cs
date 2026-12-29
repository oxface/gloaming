using System.Data.Common;
using Gloaming.CommandReceipts.Behaviour;
using Gloaming.CommandReceipts.EntityFrameworkCore.SqlServer;
using Gloaming.CommandReceipts.SqlServer;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.CommandReceipts.SqlServer.IntegrationTests;

internal sealed class SqlServerMappedTableHarness(SqlServerFixture sqlServer)
    : MappedTableHarness(new SqlServerDatabase(sqlServer))
{
    public override string Schema => "app";

    public override string CreateSchemaSql => "CREATE SCHEMA app";

    // A name of 128 UTF-16 code units is cut in the names of the key and the check, in one of the
    // two between the two code units of a character.
    public override IReadOnlyList<string> TableNames =>
        [
            "Results [in] progress",
            "w" + string.Concat(Enumerable.Repeat("😀", 63)) + "w",
            string.Concat(Enumerable.Repeat("😀", 64)),
            new('a', 128),
        ];

    // SQL Server refuses a name of 129 UTF-16 code units.
    public override IReadOnlyList<string> NamesOverTheLimit => [new('a', 129)];

    public override ModelBuilder Map(ModelBuilder model, string schema, string table) =>
        model.ConfigureSqlServerCommandReceiptTable(schema, table);

    public override ModelBuilder Map(ModelBuilder model, string schema) =>
        model.ConfigureSqlServerCommandReceiptTable(schema);

    public override CommandReceiptStore Store(string schema, string table) =>
        new SqlServerCommandReceipts(schema, table);

    public override CommandReceiptStore Store(string schema) =>
        new SqlServerCommandReceipts(schema);

    public override Task VerifyTableAsync(
        DbConnection connection,
        CommandReceiptStore store,
        CancellationToken cancellationToken
    ) => ((SqlServerCommandReceipts)store).VerifyTableAsync(connection, cancellationToken);

    // The connection owns its database, so SQL Server shows it the text of every definition.
    public override string CatalogSql => """
        SELECT 'table', t.name, t.temporal_type, t.is_memory_optimized, t.lock_escalation_desc
        FROM sys.tables t WHERE t.schema_id = SCHEMA_ID('app');

        SELECT 'column', t.name, c.column_id, c.name, y.name, c.max_length, c.precision, c.scale,
            c.collation_name, c.is_nullable, c.is_identity, c.is_computed, c.is_sparse,
            c.is_rowguidcol, c.is_ansi_padded, c.is_masked, c.generated_always_type
        FROM sys.tables t
        JOIN sys.columns c ON c.object_id = t.object_id
        JOIN sys.types y ON y.user_type_id = c.user_type_id
        WHERE t.schema_id = SCHEMA_ID('app');

        SELECT 'default', d.name FROM sys.default_constraints d WHERE d.schema_id = SCHEMA_ID('app');

        SELECT 'check', k.name, k.is_system_named, k.is_disabled, k.is_not_trusted, k.definition
        FROM sys.check_constraints k WHERE k.schema_id = SCHEMA_ID('app');

        SELECT 'key', k.name, k.type, k.is_system_named
        FROM sys.key_constraints k WHERE k.schema_id = SCHEMA_ID('app');

        SELECT 'foreign key', k.name FROM sys.foreign_keys k WHERE k.schema_id = SCHEMA_ID('app');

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
