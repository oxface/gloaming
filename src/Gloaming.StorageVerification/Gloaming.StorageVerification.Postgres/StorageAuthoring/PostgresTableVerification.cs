using System.Data.Common;
using Gloaming.AdoNet.StorageAuthoring;
using Gloaming.StorageVerification.StorageAuthoring;

namespace Gloaming.StorageVerification.Postgres.StorageAuthoring;

/// <summary>Compares a live PostgreSQL table with the table that a storage package's DDL text
/// creates.</summary>
/// <remarks>PostgreSQL holds only identical names equal, and prints every definition with the names
/// that the columns have now. The verification needs <c>TEMPORARY</c> on the database and a
/// connection that can write. It needs no <c>CREATE</c> on a schema and no right on the
/// table.</remarks>
public sealed class PostgresTableVerification : TableVerification
{
    /// <summary>The schema for which <c>createExpectedSql</c> is written: PostgreSQL's name for the
    /// session's temporary schema.</summary>
    public const string ExpectedSchema = "pg_temp";

    // Types, functions and collations outside pg_catalog stay qualified, whatever the login's search
    // path, and a temporary table never stands in for a catalog of the same name.
    private const string Rendering = "SET LOCAL search_path = pg_catalog, pg_temp;\n";

    private const string Table = """
        WITH t AS (
            SELECT c.oid, c.relname
            FROM pg_class c
            WHERE c.relname = @name AND c.relkind IN ('r', 'p')
                AND c.relnamespace = CASE WHEN @schema = 'pg_temp' THEN pg_my_temp_schema()
                    ELSE (SELECT n.oid FROM pg_namespace n WHERE n.nspname = @schema) END
        )

        """;

    // A domain refuses null by itself or through a domain that it is over, and attnotnull doesn't
    // say so. A NOT NULL constraint that is not valid checks new rows, and attnotnull is set for it;
    // a server that has none of them lists no constraint of that type.
    //
    // A foreign key of the temporary table references a temporary table, which stands for the live
    // table in @references_schema and @references_name. The index definition starts after the
    // table's name, which can hold any text, and leaves out storage parameters, which a consumer may
    // tune. A unique constraint counts as the unique index it creates, unless it is deferrable, which
    // ON CONFLICT can't use.
    private const string Description = $"""
        {Table}SELECT a.attname::text,
            concat(format_type(a.atttypid, a.atttypmod),
                CASE WHEN a.attcollation <> y.typcollation THEN ' COLLATE ' || a.attcollation::regcollation::text END,
                CASE WHEN a.attidentity <> '' THEN ' IDENTITY' WHEN a.attgenerated <> '' THEN ' GENERATED' END),
            NOT (a.attnotnull OR EXISTS (
                WITH RECURSIVE domains AS (
                    SELECT y.typnotnull, y.typbasetype
                    UNION ALL
                    SELECT b.typnotnull, b.typbasetype FROM domains JOIN pg_type b ON b.oid = domains.typbasetype
                )
                SELECT FROM domains WHERE typnotnull)),
            pg_get_expr(d.adbin, d.adrelid),
            a.attidentity <> '' OR a.attgenerated <> '' OR y.typdefault IS NOT NULL,
            CASE WHEN EXISTS (
                SELECT FROM pg_constraint k
                WHERE k.conrelid = a.attrelid AND k.contype = 'n' AND k.conkey[1] = a.attnum AND NOT k.convalidated)
                THEN 'NOT NULL by a constraint that is not valid; validate it with ALTER TABLE … VALIDATE CONSTRAINT' END
        FROM t
        JOIN pg_attribute a ON a.attrelid = t.oid AND a.attnum > 0 AND NOT a.attisdropped
        JOIN pg_type y ON y.oid = a.atttypid
        LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
        ORDER BY a.attnum;

        {Table}SELECT CASE k.contype WHEN 'p' THEN 'primary key' WHEN 'f' THEN 'foreign key' ELSE 'check constraint' END,
            regexp_replace(definition.sql, ' NOT (VALID|ENFORCED)$', ''),
            CASE substring(definition.sql FROM ' NOT (VALID|ENFORCED)$')
                WHEN 'VALID' THEN 'not valid; validate it with ALTER TABLE … VALIDATE CONSTRAINT'
                WHEN 'ENFORCED' THEN 'not enforced; drop it and add it again as ENFORCED' END
        FROM t
        JOIN pg_constraint k ON k.conrelid = t.oid AND k.contype IN ('p', 'f', 'c')
        LEFT JOIN pg_class r ON r.oid = k.confrelid
        LEFT JOIN pg_namespace n ON n.oid = r.relnamespace
        CROSS JOIN LATERAL (
            SELECT CASE WHEN k.contype = 'f'
                THEN replace(
                    pg_get_constraintdef(k.oid),
                    ' REFERENCES ' || k.confrelid::regclass || '(',
                    ' REFERENCES ' || CASE WHEN r.relnamespace = pg_my_temp_schema()
                        THEN format('%I.%I', @references_schema, @references_name)
                        ELSE format('%I.%I', n.nspname, r.relname) END || ' (')
                ELSE pg_get_constraintdef(k.oid) END
        ) AS definition(sql)
        UNION ALL
        SELECT 'index',
            concat(CASE WHEN i.indisunique THEN 'UNIQUE ' END,
                regexp_replace(
                    substring(definition.sql FROM position(definition.name IN definition.sql) + length(definition.name)),
                    ' WITH \([^)]*\)', '')),
            CASE WHEN NOT i.indisvalid THEN 'not valid; drop it and create it again' END
        FROM t
        JOIN pg_index i ON i.indrelid = t.oid AND i.indimmediate AND NOT i.indisprimary
        CROSS JOIN LATERAL (
            SELECT pg_get_indexdef(i.indexrelid), format('.%I ', t.relname)
        ) AS definition(sql, name)
        """;

    /// <summary>Names the live table and the DDL text to compare it with.</summary>
    /// <param name="capability">What the table stores, such as <c>outbox</c>.</param>
    /// <param name="schema">The live table's schema.</param>
    /// <param name="table">The live table's name.</param>
    /// <param name="createExpectedSql">The DDL text, written for tables in
    /// <see cref="ExpectedSchema"/>.</param>
    /// <param name="expectedTable">The table in that text to compare the live one with.</param>
    /// <exception cref="ArgumentException">An argument is blank.</exception>
    public PostgresTableVerification(
        string capability,
        string schema,
        string table,
        string createExpectedSql,
        string expectedTable
    )
        : base(
            capability,
            schema,
            table,
            Rendering + createExpectedSql,
            ExpectedSchema,
            expectedTable
        )
    {
        // The base class checks Rendering and the text together, which is never blank.
        ArgumentException.ThrowIfNullOrWhiteSpace(createExpectedSql);
    }

    /// <summary>The schema of <see cref="ReferencedTable"/>.</summary>
    public string? ReferencedSchema { get; init; }

    /// <summary>The live table that a foreign key must reference where the DDL text references a
    /// temporary one; null when the text has no foreign key.</summary>
    public string? ReferencedTable { get; init; }

    // Asked beforehand, because the package interprets no driver error code.
    /// <inheritdoc/>
    protected override async Task<DbTransaction> BeginAsync(
        DbConnection connection,
        CancellationToken cancellationToken
    )
    {
        var transaction = await base.BeginAsync(connection, cancellationToken);
        try
        {
            await using var command = CreateCommand(
                transaction,
                """
                SELECT CASE
                    WHEN NOT pg_catalog.has_database_privilege(pg_catalog.current_database(), 'TEMPORARY')
                        THEN pg_catalog.format('the TEMPORARY privilege on database %I for role %I', pg_catalog.current_database(), current_user)
                    WHEN pg_catalog.current_setting('transaction_read_only') = 'on'
                        THEN 'a connection that can write; this one is read-only' END
                """
            );
            if (
                await DriverCallCancellation.ExecuteScalarAsync(command, cancellationToken)
                is string missing
            )
                throw new InvalidOperationException(
                    $"Table verification creates a temporary table and needs {missing}."
                );

            return transaction;
        }
        catch
        {
            await transaction.DisposeAsync();
            throw;
        }
    }

    /// <inheritdoc/>
    protected override Task<DbCommand> DescribeAsync(
        DbTransaction transaction,
        string schema,
        string table,
        CancellationToken cancellationToken
    )
    {
        var command = CreateCommand(transaction, Description);
        AddParameter(command, "schema", schema);
        AddParameter(command, "name", table);
        AddParameter(command, "references_schema", ReferencedSchema);
        AddParameter(command, "references_name", ReferencedTable);
        return Task.FromResult(command);
    }
}
