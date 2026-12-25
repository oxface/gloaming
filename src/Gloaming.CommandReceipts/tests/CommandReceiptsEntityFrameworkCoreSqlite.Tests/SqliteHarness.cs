using System.Data.Common;
using Gloaming.CommandReceipts.Behaviour;
using Gloaming.CommandReceipts.EntityFrameworkCore.Sqlite;
using Gloaming.CommandReceipts.Sqlite;
using Gloaming.EntityFrameworkCore.Sqlite;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.CommandReceipts.EntityFrameworkCoreSqlite.Tests;

internal sealed class SqliteHarness(SqliteFixture sqlite)
    : MappedTableHarness(new SqliteDatabase(sqlite))
{
    public override string Schema => "main";

    // SQLite cuts no name.
    public override IReadOnlyList<string> TableNames =>
        ["Results \"in\" progress, it's [a] `n\u00e4me`", new('r', 200)];

    public override IReadOnlyList<string> RejectedNames => [" ", "a\0b"];

    public override ModelBuilder Map(ModelBuilder model, string schema, string table) =>
        model.ConfigureSqliteCommandReceiptTable(schema, table);

    public override ModelBuilder Map(ModelBuilder model, string schema) =>
        model.ConfigureSqliteCommandReceiptTable(schema);

    public override void Configure(DbContextOptionsBuilder options) =>
        options.UseSqliteStrictTables();

    public override CommandReceiptStore Store(string schema, string table) =>
        new SqliteCommandReceipts(schema, table);

    public override CommandReceiptStore Store(string schema) => new SqliteCommandReceipts(schema);

    public override Task VerifyTableAsync(
        DbConnection connection,
        CommandReceiptStore store,
        CancellationToken cancellationToken
    ) => ((SqliteCommandReceipts)store).VerifyTableAsync(connection, cancellationToken);

    // The pragmas show no check and no collation of a column, so the last query lists the lines of
    // each statement: EF and the DDL text both write one column or constraint on a line. It leaves
    // out the key's line, because EF names the key and the text doesn't.
    public override string CatalogSql => """
        SELECT concat_ws(' ', 'object', type, name, tbl_name) FROM sqlite_schema WHERE sql IS NOT NULL;

        SELECT concat_ws(' ', 'table', name, 'strict', strict, 'without rowid', wr)
        FROM pragma_table_list WHERE schema = 'main' AND name NOT LIKE 'sqlite\_%' ESCAPE '\';

        SELECT concat_ws(' ', 'column', t.name, c.cid, c.name, c.type, 'not null', c."notnull",
            'default', c.dflt_value, 'key', c.pk, 'hidden', c.hidden)
        FROM sqlite_schema t, pragma_table_xinfo(t.name) c WHERE t.type = 'table';

        SELECT concat_ws(' ', 'index', t.name, i.origin, i."unique", i.partial, (
            SELECT group_concat(concat_ws(' ', name, coll, "desc"), ', ' ORDER BY seqno)
            FROM pragma_index_xinfo(i.name) WHERE key
        ))
        FROM sqlite_schema t, pragma_index_list(t.name) i WHERE t.type = 'table';

        SELECT concat_ws(' ', 'line', trim(replace(line.value, '"', ''), ' ,'))
        FROM sqlite_schema t, json_each('[' || replace(json_quote(t.sql), '\n', '","') || ']') line
        WHERE t.sql IS NOT NULL AND line.value NOT LIKE '%PRIMARY KEY (%';
        """;
}
