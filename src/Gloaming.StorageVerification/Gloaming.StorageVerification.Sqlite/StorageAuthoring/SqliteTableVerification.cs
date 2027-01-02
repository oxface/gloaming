using System.Data;
using System.Data.Common;
using Gloaming.AdoNet.StorageAuthoring;
using Gloaming.StorageVerification.StorageAuthoring;

namespace Gloaming.StorageVerification.Sqlite.StorageAuthoring;

/// <summary>Compares a live SQLite table with the table that a storage package's DDL text
/// creates.</summary>
/// <remarks>Its temporary table is in the connection's own <c>temp</c> database, so it takes no write
/// lock on the live table's database. SQLite holds two names equal that differ only in the case of
/// ASCII letters. It stores checks, collations and index predicates only as the text they were
/// written in, which is compared without regard to quotes around names, spacing, comments and,
/// outside string literals, the case of ASCII letters.</remarks>
public sealed class SqliteTableVerification : TableVerification
{
    /// <summary>The schema for which <c>createExpectedSql</c> is written: the connection's temporary
    /// database.</summary>
    public const string ExpectedSchema = "temp";

    // SQLite matches names without regard to ASCII case, those of collations too, and lists an
    // index's collation as it was written. BINARY is the default, so a column that states it is as
    // one that doesn't. A unique constraint counts as the unique index it creates, because such a
    // constraint can't be added to an existing table. An INTEGER PRIMARY KEY is the rowid and has
    // no index. The stores address rows by rowid. Foreign keys are listed from the last one in the
    // statement to the first, and only the statement says whether one is deferred.
    private const string Description = """
        SELECT lower(c.name),
            upper(c.type)
                || coalesce(' COLLATE ' || (SELECT value FROM json_each(@definitions, '$.collations') WHERE key = lower(c.name) AND value <> 'BINARY'), '')
                || CASE WHEN c.hidden <> 0 THEN ' GENERATED' ELSE '' END,
            NOT c."notnull",
            (SELECT value FROM json_each(@definitions, '$.defaults') WHERE key = lower(c.name)),
            c.hidden <> 0,
            NULL
        FROM pragma_table_xinfo(@name, @schema) c
        ORDER BY c.cid;

        SELECT 'primary key', '(' || lower(name) || ')',
            (SELECT value FROM json_each(@definitions, '$.conflicts') WHERE key = lower(name))
        FROM pragma_table_xinfo(@name, @schema)
        WHERE pk > 0 AND NOT EXISTS (SELECT 1 FROM pragma_index_list(@name, @schema) WHERE origin = 'pk')
        UNION ALL
        SELECT 'foreign key', '(' || group_concat(source, ', ') || ') REFERENCES ' || parent
            || CASE WHEN group_concat(target, ', ') <> group_concat(source, ', ') THEN ' (' || group_concat(target, ', ') || ')' ELSE '' END
            || CASE WHEN on_update <> 'NO ACTION' THEN ' ON UPDATE ' || on_update ELSE '' END
            || CASE WHEN on_delete <> 'NO ACTION' THEN ' ON DELETE ' || on_delete ELSE '' END,
            (SELECT value FROM json_each(@definitions, '$.deferrals') WHERE key = k.id)
        FROM (
            SELECT id, lower("from") AS source, lower("to") AS target, on_update, on_delete,
                CASE WHEN @schema = 'temp' OR "table" = @references COLLATE NOCASE THEN @references ELSE "table" END AS parent
            FROM pragma_foreign_key_list(@name, @schema)
            ORDER BY id, seq
        ) k
        GROUP BY id
        UNION ALL
        SELECT CASE WHEN l.origin = 'pk' THEN 'primary key' ELSE 'index' END,
            CASE WHEN l."unique" AND l.origin <> 'pk' THEN 'UNIQUE ' ELSE '' END || '(' || (
                SELECT group_concat(item, ', ')
                FROM (
                    SELECT coalesce(lower(x.name), 'an expression')
                        || CASE WHEN upper(x.coll) <> 'BINARY' THEN ' COLLATE ' || upper(x.coll) ELSE '' END
                        || CASE WHEN x."desc" THEN ' DESC' ELSE '' END AS item
                    FROM pragma_index_xinfo(l.name, @schema) x
                    WHERE x.key
                    ORDER BY x.seqno
                )
            ) || ')' || coalesce(' WHERE ' || (SELECT value FROM json_each(@definitions, '$.predicates') WHERE key = l.name), ''),
            (
                SELECT value FROM json_each(@definitions, '$.conflicts')
                WHERE l.origin <> 'c' AND key = (
                    SELECT group_concat(name, ', ')
                    FROM (SELECT lower(name) AS name FROM pragma_index_info(l.name, @schema) ORDER BY seqno)
                )
            )
        FROM pragma_index_list(@name, @schema) l
        UNION ALL
        SELECT 'check constraint', value, NULL FROM json_each(@definitions, '$.checks')
        UNION ALL
        SELECT 'table option', 'STRICT', NULL
        FROM pragma_table_list
        WHERE schema = @schema COLLATE NOCASE AND name = @name COLLATE NOCASE AND strict
        UNION ALL
        SELECT 'rowid', 'the table is WITHOUT ROWID', NULL
        FROM pragma_table_list
        WHERE schema = @schema COLLATE NOCASE AND name = @name COLLATE NOCASE AND NOT wr;
        """;

    /// <summary>Names the live table and the DDL text to compare it with.</summary>
    /// <param name="capability">What the table stores, such as <c>outbox</c>.</param>
    /// <param name="schema">The live table's database on the connection, such as
    /// <c>main</c>.</param>
    /// <param name="table">The live table's name.</param>
    /// <param name="createExpectedSql">The DDL text, written for tables in
    /// <see cref="ExpectedSchema"/>.</param>
    /// <param name="expectedTable">The table in that text to compare the live one with.</param>
    /// <exception cref="ArgumentException">An argument is blank.</exception>
    public SqliteTableVerification(
        string capability,
        string schema,
        string table,
        string createExpectedSql,
        string expectedTable
    )
        : base(capability, schema, table, createExpectedSql, ExpectedSchema, expectedTable) { }

    /// <summary>The live table, in the same database, that a foreign key must reference where the DDL
    /// text references a temporary one; null when the text has no foreign key.</summary>
    public string? ReferencedTable { get; init; }

    // The driver begins IMMEDIATE, which takes the live database's write lock, at every isolation
    // level but this one. The temporary database has no other writer.
    /// <inheritdoc/>
    protected override async Task<DbTransaction> BeginAsync(
        DbConnection connection,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(connection);

        try
        {
            return await DatabaseCancellation.AwaitAndTranslateAsync(
                BeginDriverAsync(),
                cancellationToken
            );
        }
        // The driver refuses its own transaction, and SQLite one that the caller began as text.
        catch (Exception refusal) when (refusal is InvalidOperationException or DbException)
        {
            throw new InvalidOperationException(
                "Table verification requires an open connection without a transaction; it begins its own.",
                refusal
            );
        }

        async Task<DbTransaction> BeginDriverAsync() =>
            await connection.BeginTransactionAsync(
                IsolationLevel.ReadUncommitted,
                cancellationToken
            );
    }

    /// <inheritdoc/>
    protected override async Task<DbCommand> DescribeAsync(
        DbTransaction transaction,
        string schema,
        string table,
        CancellationToken cancellationToken
    )
    {
        var definitions = new SqliteDefinitions();
        await using (
            var stored = CreateCommand(
                transaction,
                $"""
                SELECT type, name, sql FROM {Quote(schema)}.sqlite_master
                WHERE tbl_name = @name COLLATE NOCASE AND type IN ('table', 'index') AND sql IS NOT NULL
                UNION ALL
                SELECT 'default', name, dflt_value FROM pragma_table_xinfo(@name, @schema)
                WHERE dflt_value IS NOT NULL
                """
            )
        )
        {
            AddParameter(stored, "schema", schema);
            AddParameter(stored, "name", table);
            var texts = await DriverRows.ReadAsync(
                stored,
                row => (Kind: row.GetString(0), Name: row.GetString(1), Sql: row.GetString(2)),
                cancellationToken
            );
            foreach (var (kind, name, sql) in texts)
                definitions.Add(kind, name, sql);
        }

        var command = CreateCommand(transaction, Description);
        AddParameter(command, "schema", schema);
        AddParameter(command, "name", table);
        AddParameter(command, "references", ReferencedTable);
        AddParameter(command, "definitions", definitions.ToJson());
        return command;
    }

    private static string Quote(string identifier) =>
        $"\"{identifier.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
}
