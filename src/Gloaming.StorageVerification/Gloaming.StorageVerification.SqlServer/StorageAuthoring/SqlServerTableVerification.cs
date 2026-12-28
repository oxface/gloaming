using System.Data.Common;
using System.Text.RegularExpressions;
using Gloaming.StorageVerification.StorageAuthoring;

namespace Gloaming.StorageVerification.SqlServer.StorageAuthoring;

/// <summary>Compares a live SQL Server table with the table that a storage package's DDL text
/// creates.</summary>
/// <remarks>
/// <para>
/// SQL Server compares names under the collation of the database's catalog. The verification has it
/// compare columns, and the columns of keys and indexes, with <c>=</c> under that collation. The
/// text of a check or an index filter keeps each name in brackets as that text wrote it.
/// <c>REPLACE</c> under the same collation finds the names there, and the rest of the text is
/// compared exactly. A check, or an index with a filter, whose text still differs is reported as
/// missing, with the definition that is expected.
/// </para>
/// <para>
/// It compares no foreign key, because no Gloaming table on SQL Server has one. It needs
/// <c>VIEW DEFINITION</c> on the table: without it, SQL Server hides the text of checks, defaults
/// and index filters. Any login may create a temporary table.
/// </para>
/// </remarks>
public sealed partial class SqlServerTableVerification : TableVerification
{
    /// <summary>The schema for which <c>createExpectedSql</c> is written.</summary>
    /// <remarks>SQL Server ignores the schema of a temporary table.</remarks>
    public const string ExpectedSchema = "dbo";

    // {0} is the catalog of the database that holds the table: "tempdb." or "". {1} is the hint for
    // reading it. Two verifications at once would each wait in tempdb for the other's uncommitted
    // table, and SQL Server would end one as a deadlock victim, so a session reads its own temporary
    // table without locks. A live table is read with them: an uncommitted migration doesn't count.
    // {2} is that hint for a lookup by the parent table. In a small database SQL Server would scan
    // for it, and wait for an uncommitted migration of any other table. {3} is the list of the @named
    // parameters as rows.
    private const string Unreadable = """
        SELECT CASE WHEN EXISTS (SELECT 1 FROM {0}sys.check_constraints{2} WHERE parent_object_id = OBJECT_ID(@table) AND definition IS NULL)
            OR EXISTS (SELECT 1 FROM {0}sys.default_constraints{2} WHERE parent_object_id = OBJECT_ID(@table) AND definition IS NULL)
            OR EXISTS (SELECT 1 FROM {0}sys.indexes{1} WHERE object_id = OBJECT_ID(@table) AND has_filter = 1 AND filter_definition IS NULL)
            THEN 1 ELSE 0 END
        """;

    // Gives the names of the table's columns, and those in the text of its checks and index
    // filters, in the spelling of the temporary table. The server matches them under
    // CATALOG_DEFAULT, the collation in which it finds the columns of a statement. It stores the
    // text of a check or a filter with each name in brackets, in the spelling of that text and not
    // of the column. So each text goes through one REPLACE for each expected column, which writes
    // the expected spelling wherever REPLACE finds the name under that collation.
    private const string Names = """
        DECLARE @columns TABLE (position int PRIMARY KEY, name sysname COLLATE DATABASE_DEFAULT);
        INSERT @columns
        SELECT ROW_NUMBER() OVER (ORDER BY column_id), name
        FROM tempdb.sys.columns WITH (NOLOCK)
        WHERE object_id = OBJECT_ID(@expected, N'U');

        DECLARE @names TABLE (column_id int PRIMARY KEY, name sysname COLLATE DATABASE_DEFAULT);
        INSERT @names
        SELECT c.column_id, COALESCE(e.name, c.name COLLATE DATABASE_DEFAULT)
        FROM {0}sys.columns c{1}
        LEFT JOIN @columns e ON e.name = c.name COLLATE CATALOG_DEFAULT
        WHERE c.object_id = OBJECT_ID(@table, N'U');

        DECLARE @texts TABLE (object_id int, index_id int, definition nvarchar(max) COLLATE DATABASE_DEFAULT, PRIMARY KEY (object_id, index_id));
        INSERT @texts
        SELECT object_id, 0, definition
        FROM {0}sys.check_constraints{2}
        WHERE parent_object_id = OBJECT_ID(@table, N'U');
        INSERT @texts
        SELECT object_id, index_id, filter_definition
        FROM {0}sys.indexes{1}
        WHERE object_id = OBJECT_ID(@table, N'U') AND has_filter = 1;

        DECLARE @position int = (SELECT COUNT(*) FROM @columns);
        WHILE @position > 0
        BEGIN
            UPDATE t
            SET definition = REPLACE(t.definition COLLATE CATALOG_DEFAULT, QUOTENAME(c.name), QUOTENAME(c.name))
            FROM @texts t
            JOIN @columns c ON c.position = @position;
            SET @position -= 1;
        END;
        """;

    // A column of a temporary table that states no collation takes one that says nothing about the
    // live table: tempdb's, or that of a contained database. It stands for the database's default.
    // The catalog's names can have another collation than the database, by CATALOG_COLLATION or
    // containment, and two collations don't concatenate; DATABASE_DEFAULT settles each value. SQL
    // Server finds the index that a hint names under the catalog's collation, CATALOG_DEFAULT, so
    // the name is compared under that one. A contained database also adds @suffix and a number to the
    // name of a temporary table's index.
    private const string Description = $$"""
        {{Names}}

        SELECT n.name,
            CONCAT(t.name COLLATE DATABASE_DEFAULT,
                CASE
                    WHEN t.name IN (N'nvarchar', N'nchar') AND c.max_length > 0 THEN CONCAT(N'(', c.max_length / 2, N')')
                    WHEN t.name IN (N'varchar', N'char', N'varbinary', N'binary') AND c.max_length > 0 THEN CONCAT(N'(', c.max_length, N')')
                    WHEN c.max_length = -1 THEN N'(max)'
                    WHEN t.name IN (N'datetimeoffset', N'datetime2', N'time') THEN CONCAT(N'(', c.scale, N')')
                    WHEN t.name IN (N'decimal', N'numeric') THEN CONCAT(N'(', c.precision, N', ', c.scale, N')') END,
                N' COLLATE ' + CASE
                    WHEN c.collation_name IS NOT NULL AND @collated NOT LIKE N'%,' + c.name + N',%'
                        THEN CAST(DATABASEPROPERTYEX(DB_NAME(), 'Collation') AS nvarchar(128))
                    ELSE c.collation_name END COLLATE DATABASE_DEFAULT,
                CASE WHEN c.is_identity = 1 THEN N' IDENTITY' WHEN c.is_computed = 1 THEN N' COMPUTED' END),
            c.is_nullable,
            NULLIF(d.definition, N'(NULL)'),
            CAST(CASE WHEN c.is_identity = 1 OR c.is_computed = 1 OR c.generated_always_type <> 0 OR t.name = N'timestamp' THEN 1 ELSE 0 END AS bit)
        FROM {0}sys.columns c{1}
        JOIN @names n ON n.column_id = c.column_id
        JOIN {0}sys.types t{1} ON t.user_type_id = c.user_type_id
        LEFT JOIN {0}sys.default_constraints d{1} ON d.object_id = c.default_object_id
        WHERE c.object_id = OBJECT_ID(@table, N'U')
        ORDER BY c.column_id;

        SELECT N'check constraint', d.definition,
            CASE WHEN k.is_disabled = 1 THEN N'disabled; enable it with ALTER TABLE … WITH CHECK CHECK CONSTRAINT'
                WHEN k.is_not_trusted = 1 THEN N'not trusted; validate it with ALTER TABLE … WITH CHECK CHECK CONSTRAINT' END
        FROM {0}sys.check_constraints k{2}
        JOIN @texts d ON d.object_id = k.object_id AND d.index_id = 0
        WHERE k.parent_object_id = OBJECT_ID(@table, N'U')
        UNION ALL
        SELECT CASE WHEN i.is_primary_key = 1 THEN N'primary key' ELSE N'index' END,
            CONCAT((SELECT n.name + N' ' FROM (VALUES {3}) AS n (name)
                    WHERE i.name COLLATE CATALOG_DEFAULT = n.name OR LEFT(i.name COLLATE CATALOG_DEFAULT, LEN(n.name + @suffix)) = n.name + @suffix),
                CASE WHEN i.is_unique = 1 AND i.is_primary_key = 0 THEN N'UNIQUE ' END,
                i.type_desc COLLATE DATABASE_DEFAULT,
                N' (' + (SELECT STRING_AGG(CONCAT(CAST(n.name AS nvarchar(max)), CASE WHEN x.is_descending_key = 1 THEN N' DESC' END), N', ') WITHIN GROUP (ORDER BY x.key_ordinal)
                    FROM {0}sys.index_columns x{1} JOIN @names n ON n.column_id = x.column_id
                    WHERE x.object_id = i.object_id AND x.index_id = i.index_id AND x.key_ordinal > 0) COLLATE DATABASE_DEFAULT + N')',
                N' INCLUDE (' + (SELECT STRING_AGG(CAST(n.name AS nvarchar(max)), N', ') WITHIN GROUP (ORDER BY n.name)
                    FROM {0}sys.index_columns x{1} JOIN @names n ON n.column_id = x.column_id
                    WHERE x.object_id = i.object_id AND x.index_id = i.index_id AND x.is_included_column = 1) COLLATE DATABASE_DEFAULT + N')',
                N' WHERE ' + d.definition),
            CASE WHEN i.is_disabled = 1 THEN N'disabled; enable it with ALTER INDEX … REBUILD'
                WHEN i.ignore_dup_key = 1 THEN N'set to IGNORE_DUP_KEY = ON and drops a duplicate row instead of refusing it; create it again with IGNORE_DUP_KEY = OFF' END
        FROM {0}sys.indexes i{1}
        LEFT JOIN @texts d ON d.object_id = i.object_id AND d.index_id = i.index_id
        WHERE i.object_id = OBJECT_ID(@table, N'U') AND i.type > 0 AND i.is_hypothetical = 0;
        """;

    // The columns for which the DDL text states a collation.
    private readonly string _collated;

    private readonly string _expectedTable;

    /// <summary>Names the live table and the DDL text to compare it with.</summary>
    /// <param name="capability">What the table stores, such as <c>outbox</c>.</param>
    /// <param name="schema">The live table's schema.</param>
    /// <param name="table">The live table's name.</param>
    /// <param name="createExpectedSql">The DDL text, written for <paramref name="expectedTable"/> in
    /// <see cref="ExpectedSchema"/>.</param>
    /// <param name="expectedTable">The temporary table's name, which starts with <c>#</c>.</param>
    /// <exception cref="ArgumentException">An argument is blank, or
    /// <paramref name="expectedTable"/> doesn't start with <c>#</c>.</exception>
    public SqlServerTableVerification(
        string capability,
        string schema,
        string table,
        string createExpectedSql,
        string expectedTable
    )
        : base(capability, schema, table, createExpectedSql, ExpectedSchema, expectedTable)
    {
        if (!IsTemporary(expectedTable))
            throw new ArgumentException(
                "Use the name of a temporary table, which starts with '#'.",
                nameof(expectedTable)
            );

        _expectedTable = expectedTable;
        _collated =
            $",{string.Join(',', StatedCollation().Matches(createExpectedSql).Select(match => match.Groups[1].Value))},";
    }

    /// <summary>The indexes that a statement of the store names in a hint.</summary>
    /// <remarks>Each is compared with its name; every other index only by its definition.</remarks>
    public IReadOnlyList<string> NamedIndexes { get; init; } = [];

    // SqlClient refuses only a transaction begun through it. After BEGIN TRANSACTION as text, it would
    // begin a nested one, whose rollback ends both. Without a table in it, the query opens no
    // transaction under IMPLICIT_TRANSACTIONS.
    /// <inheritdoc/>
    protected override async Task<DbTransaction> BeginAsync(
        DbConnection connection,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(connection);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT @@TRANCOUNT";
        try
        {
            if (
                await DriverCallCancellation.RunAsync(command.ExecuteScalarAsync, cancellationToken)
                is not 0
            )
                throw new InvalidOperationException("@@TRANCOUNT is not 0.");
        }
        // SqlClient refuses the query too, without a transaction of its own that is open.
        catch (InvalidOperationException refusal)
        {
            throw new InvalidOperationException(
                "Table verification requires an open connection without a transaction; it begins its own.",
                refusal
            );
        }

        return await base.BeginAsync(connection, cancellationToken);
    }

    /// <inheritdoc/>
    protected override async Task<DbCommand> DescribeAsync(
        DbTransaction transaction,
        string schema,
        string table,
        CancellationToken cancellationToken
    )
    {
        // Without VIEW DEFINITION the rows are there and their text is NULL, which would compare
        // nothing. A session reads its own temporary table's text without it.
        await using (var unreadable = Command(transaction, Unreadable, schema, table))
        {
            if (
                (int)
                    (
                        await DriverCallCancellation.RunAsync(
                            unreadable.ExecuteScalarAsync,
                            cancellationToken
                        )
                    )! == 1
            )
                throw new InvalidOperationException(
                    $"Table verification reads the text of checks, defaults and index filters and needs the VIEW DEFINITION permission on table {schema}.{table}."
                );
        }

        string named =
            NamedIndexes.Count == 0
                ? "(CAST(NULL AS sysname))"
                : string.Join(", ", NamedIndexes.Select((_, index) => $"(@named{index})"));
        var command = Command(
            transaction,
            Description.Replace("{3}", named, StringComparison.Ordinal),
            schema,
            table
        );
        for (int index = 0; index < NamedIndexes.Count; index++)
            AddParameter(command, $"named{index}", NamedIndexes[index]);

        AddParameter(command, "suffix", IsTemporary(table) ? "#&$" : null);
        // A live table's own collations all count.
        AddParameter(command, "collated", IsTemporary(table) ? _collated : null);
        AddParameter(command, "expected", ObjectName(ExpectedSchema, _expectedTable));
        return command;
    }

    private static DbCommand Command(
        DbTransaction transaction,
        string sql,
        string schema,
        string table
    )
    {
        bool temporary = IsTemporary(table);
        var command = CreateCommand(
            transaction,
            sql.Replace("{0}", temporary ? "tempdb." : "", StringComparison.Ordinal)
                .Replace("{1}", temporary ? " WITH (NOLOCK)" : "", StringComparison.Ordinal)
                .Replace(
                    "{2}",
                    temporary ? " WITH (NOLOCK, FORCESEEK)" : " WITH (FORCESEEK)",
                    StringComparison.Ordinal
                )
        );
        AddParameter(command, "table", ObjectName(schema, table));
        return command;
    }

    private static string ObjectName(string schema, string table) =>
        $"{(IsTemporary(table) ? "tempdb." : "")}{Quote(schema)}.{Quote(table)}";

    private static bool IsTemporary(string table) => table.StartsWith('#');

    private static string Quote(string identifier) =>
        $"[{identifier.Replace("]", "]]", StringComparison.Ordinal)}]";

    [GeneratedRegex(@"(\w+) nvarchar\(\d+\) COLLATE ", RegexOptions.CultureInvariant)]
    private static partial Regex StatedCollation();
}
