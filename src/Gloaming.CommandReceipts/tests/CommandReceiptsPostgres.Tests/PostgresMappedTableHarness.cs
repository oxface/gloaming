using System.Data.Common;
using System.Text;
using Gloaming.CommandReceipts.Behaviour;
using Gloaming.CommandReceipts.EntityFrameworkCore.Postgres;
using Gloaming.CommandReceipts.Postgres;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.CommandReceipts.Postgres.Tests;

internal sealed class PostgresMappedTableHarness(PostgreSqlFixture postgres)
    : MappedTableHarness(new PostgreSqlDatabase(postgres))
{
    public override string Schema => "app";

    public override string CreateSchemaSql => "CREATE SCHEMA app";

    // A name of 63 bytes shortens the names of the key and the check, between the bytes of a
    // character of two bytes or of one that is a surrogate pair in .NET.
    public override IReadOnlyList<string> TableNames =>
        [
            "Results \"in\" progress",
            AtTheLimit("w" + new string('é', 31)),
            AtTheLimit("abc" + string.Concat(Enumerable.Repeat("😀", 15))),
            AtTheLimit(new('a', 63)),
        ];

    // PostgreSQL would cut a name of 64 UTF-8 bytes, whatever its characters.
    public override IReadOnlyList<string> NamesOverTheLimit => [new('a', 64), new('é', 32)];

    private static string AtTheLimit(string name)
    {
        Assert.Equal(63, Encoding.UTF8.GetByteCount(name));
        return name;
    }

    public override ModelBuilder Map(ModelBuilder model, string schema, string table) =>
        model.ConfigurePostgresCommandReceiptTable(schema, table);

    public override ModelBuilder Map(ModelBuilder model, string schema) =>
        model.ConfigurePostgresCommandReceiptTable(schema);

    public override CommandReceiptStore Store(string schema, string table) =>
        new PostgresCommandReceipts(schema, table);

    public override CommandReceiptStore Store(string schema) => new PostgresCommandReceipts(schema);

    public override Task VerifyTableAsync(
        DbConnection connection,
        CommandReceiptStore store,
        CancellationToken cancellationToken
    ) => ((PostgresCommandReceipts)store).VerifyTableAsync(connection, cancellationToken);

    public override string CatalogSql => """
        SELECT concat_ws(' ', 'relation', c.relkind, c.relname, c.relpersistence, c.reloptions)
        FROM pg_class c WHERE c.relnamespace = 'app'::regnamespace
        UNION ALL
        SELECT concat_ws(' ', 'column', c.relname, a.attnum, a.attname,
            format_type(a.atttypid, a.atttypmod), l.collname, a.attnotnull,
            pg_get_expr(d.adbin, d.adrelid), a.attidentity, a.attgenerated)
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
