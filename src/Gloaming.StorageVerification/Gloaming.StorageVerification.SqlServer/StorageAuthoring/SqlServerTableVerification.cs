using System.Data.Common;
using System.Text.RegularExpressions;
using Gloaming.AdoNet.StorageAuthoring;
using Gloaming.StorageVerification.StorageAuthoring;

namespace Gloaming.StorageVerification.SqlServer.StorageAuthoring;

/// <summary>Compares a live SQL Server table with the table that a storage package's DDL text
/// creates.</summary>
/// <remarks>
/// <para>
/// SQL Server compares names under the collation of the database's catalog, and the verification has
/// it do so with <c>=</c> under that collation, for columns, keys, indexes and the names in the text
/// of a check or an index filter. Two such texts are equal when they differ only in the spelling of
/// names that the catalog holds equal.
/// </para>
/// <para>
/// The names are found in the form in which SQL Server stores such a text: each one in brackets,
/// each string in single quotes. A text in another form is compared as it is. A check, or an index
/// with a filter, whose text differs is reported as missing, with the definition that is expected.
/// </para>
/// <para>
/// SQL Server gives a temporary table no foreign key, whatever the DDL text says, so a table that has
/// one also declares it with <see cref="ForeignKeyColumns"/> and <see cref="ReferencedTable"/>, and
/// the live key is compared with that.
/// </para>
/// <para>
/// It needs <c>VIEW DEFINITION</c> on the table: without it, SQL Server hides the text of checks,
/// defaults and index filters. Any login may create a temporary table. The database needs
/// compatibility level 110 or higher.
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
    // parameters as rows, and {4} the texts in the expected spelling: a temporary table, or a
    // row of nulls, which equals no text. {5} adds the foreign key, where one is declared.
    //
    // The texts of checks and index filters. Without VIEW DEFINITION the rows are there and their text
    // is NULL, also that of a default.
    private const string Texts = """
        SELECT definition FROM {0}sys.check_constraints{2} WHERE parent_object_id = OBJECT_ID(@table)
        UNION ALL
        SELECT filter_definition FROM {0}sys.indexes{1} WHERE object_id = OBJECT_ID(@table) AND has_filter = 1
        UNION ALL
        SELECT definition FROM {0}sys.default_constraints{2} WHERE parent_object_id = OBJECT_ID(@table) AND definition IS NULL
        """;

    // Pairs the names in the texts with the expected columns that the server holds equal to them.
    // CATALOG_DEFAULT is the collation in which it finds the columns of a statement. {0} is the list
    // of the @name parameters as rows.
    private const string Columns = """
        SELECT n.name, c.name
        FROM (VALUES {0}) AS n (name)
        JOIN tempdb.sys.columns c WITH (NOLOCK) ON c.name = n.name COLLATE CATALOG_DEFAULT
        WHERE c.object_id = OBJECT_ID(@expected, N'U')
        """;

    // An application's own checks and filters bring as many texts as it likes, and a statement takes at
    // most 2,100 parameters. A table in the session holds any number.
    private const string CreateWritten = """
        DROP TABLE IF EXISTS #gloaming_written;
        CREATE TABLE #gloaming_written (stored nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL, written nvarchar(max) COLLATE DATABASE_DEFAULT NOT NULL);
        """;

    // Every login sees the row of its current database. It is read without locks, so the verification doesn't wait
    // for a session that creates or alters another database.
    private const string CompatibilityLevel =
        "SELECT compatibility_level FROM sys.databases WITH (NOLOCK) WHERE database_id = DB_ID()";

    // The first level that has STRING_AGG … WITHIN GROUP.
    private const byte MinCompatibilityLevel = 110;

    private const string NoneWritten =
        "(SELECT CAST(NULL AS nvarchar(max)) AS stored, CAST(NULL AS nvarchar(max)) AS written)";

    // The names or texts that one statement takes as parameters. INSERT takes no more rows.
    private const int BatchSize = 1000;

    // The name of the column c in the spelling of the temporary table, or null where it equals none of
    // that table's columns or two of them.
    private const string ExpectedName = """
        (SELECT MIN(x.name) COLLATE CATALOG_DEFAULT
            FROM tempdb.sys.columns x WITH (NOLOCK)
            WHERE x.object_id = OBJECT_ID(@expected, N'U') AND x.name = c.name COLLATE CATALOG_DEFAULT
            HAVING COUNT(*) = 1)
        """;

    // Gives the table's columns in the spelling of the temporary table. A name that equals two of its
    // columns stays, so that a column is reported.
    private const string Names = $$"""
        DECLARE @names TABLE (column_id int PRIMARY KEY, name sysname COLLATE DATABASE_DEFAULT);
        INSERT @names
        SELECT c.column_id, COALESCE(e.name, c.name) COLLATE DATABASE_DEFAULT
        FROM {0}sys.columns c{1}
        OUTER APPLY {{ExpectedName}} e (name)
        WHERE c.object_id = OBJECT_ID(@table, N'U');
        """;

    // The declared key stands for the temporary table's.
    private const string DeclaredForeignKey = """

        UNION ALL
        SELECT N'foreign key', @foreign_key, NULL
        """;

    // The live table's keys, as DeclaredForeignKey writes one. The server decides whether a key
    // references the declared table, however its name is spelled.
    private const string LiveForeignKeys = $"""

        UNION ALL
        SELECT N'foreign key',
            CONCAT(N'(', p.own, N') REFERENCES ',
                CASE WHEN k.referenced_object_id = OBJECT_ID(@references, N'U') THEN @references
                    ELSE CONCAT(QUOTENAME(OBJECT_SCHEMA_NAME(k.referenced_object_id)) COLLATE DATABASE_DEFAULT, N'.',
                        QUOTENAME(OBJECT_NAME(k.referenced_object_id)) COLLATE DATABASE_DEFAULT) END,
                N' (', p.referenced, N')',
                CASE WHEN k.delete_referential_action <> 0 THEN N' ON DELETE ' + REPLACE(k.delete_referential_action_desc COLLATE DATABASE_DEFAULT, N'_', N' ') END,
                CASE WHEN k.update_referential_action <> 0 THEN N' ON UPDATE ' + REPLACE(k.update_referential_action_desc COLLATE DATABASE_DEFAULT, N'_', N' ') END),
            CASE WHEN k.is_disabled = 1 THEN N'disabled; enable it with ALTER TABLE … WITH CHECK CHECK CONSTRAINT'
                WHEN k.is_not_trusted = 1 THEN N'not trusted; validate it with ALTER TABLE … WITH CHECK CHECK CONSTRAINT' END
        FROM sys.foreign_keys k WITH (FORCESEEK)
        CROSS APPLY (
            SELECT STRING_AGG(CAST(n.name AS nvarchar(max)), N', ') WITHIN GROUP (ORDER BY f.constraint_column_id),
                STRING_AGG(CAST(COALESCE(e.name, c.name) COLLATE DATABASE_DEFAULT AS nvarchar(max)), N', ') WITHIN GROUP (ORDER BY f.constraint_column_id)
            FROM sys.foreign_key_columns f
            JOIN @names n ON n.column_id = f.parent_column_id
            JOIN sys.columns c ON c.object_id = f.referenced_object_id AND c.column_id = f.referenced_column_id
            OUTER APPLY {ExpectedName} e (name)
            WHERE f.constraint_object_id = k.object_id) p (own, referenced)
        WHERE k.parent_object_id = OBJECT_ID(@table, N'U')
        """;

    // A column of a temporary table that states no collation takes one that says nothing about the
    // live table: tempdb's, or that of a contained database. It stands for the database's default.
    // The catalog's names can have another collation than the database, by CATALOG_COLLATION or
    // containment, and two collations don't concatenate; DATABASE_DEFAULT settles each value. SQL
    // Server finds the index that a hint names under the catalog's collation, CATALOG_DEFAULT, so
    // the name is compared under that one. A contained database also adds @suffix and a number to the
    // name of a temporary table's index. A text is written in the expected spelling only while the
    // catalog still has it as it was read: an index can be created again in between.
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
            CAST(CASE WHEN c.is_identity = 1 OR c.is_computed = 1 OR c.generated_always_type <> 0 OR t.name = N'timestamp' THEN 1 ELSE 0 END AS bit),
            NULL
        FROM {0}sys.columns c{1}
        JOIN @names n ON n.column_id = c.column_id
        JOIN {0}sys.types t{1} ON t.user_type_id = c.user_type_id
        LEFT JOIN {0}sys.default_constraints d{1} ON d.object_id = c.default_object_id
        WHERE c.object_id = OBJECT_ID(@table, N'U')
        ORDER BY c.column_id;

        SELECT N'check constraint', COALESCE(w.written, k.definition COLLATE DATABASE_DEFAULT),
            CASE WHEN k.is_disabled = 1 THEN N'disabled; enable it with ALTER TABLE … WITH CHECK CHECK CONSTRAINT'
                WHEN k.is_not_trusted = 1 THEN N'not trusted; validate it with ALTER TABLE … WITH CHECK CHECK CONSTRAINT' END
        FROM {0}sys.check_constraints k{2}
        LEFT JOIN {4} AS w ON w.stored = k.definition COLLATE Latin1_General_100_BIN2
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
                N' WHERE ' + COALESCE(w.written, i.filter_definition COLLATE DATABASE_DEFAULT)),
            CASE WHEN i.is_disabled = 1 THEN N'disabled; enable it with ALTER INDEX … REBUILD'
                WHEN i.ignore_dup_key = 1 THEN N'set to IGNORE_DUP_KEY = ON and drops a duplicate row instead of refusing it; create it again with IGNORE_DUP_KEY = OFF' END
        FROM {0}sys.indexes i{1}
        LEFT JOIN {4} AS w ON w.stored = i.filter_definition COLLATE Latin1_General_100_BIN2
        WHERE i.object_id = OBJECT_ID(@table, N'U') AND i.type > 0 AND i.is_hypothetical = 0{5};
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

    /// <summary>The columns of the DDL text's foreign key, in its order; empty when the text has
    /// none.</summary>
    /// <remarks>They reference columns of the same names, without a referential action.</remarks>
    public IReadOnlyList<string> ForeignKeyColumns { get; init; } = [];

    /// <summary>The schema of <see cref="ReferencedTable"/>.</summary>
    public string? ReferencedSchema { get; init; }

    /// <summary>The live table that the foreign key must reference; null when the text has
    /// none.</summary>
    public string? ReferencedTable { get; init; }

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
                await DriverCallCancellation.ExecuteScalarAsync(command, cancellationToken) is not 0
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

        var transaction = await base.BeginAsync(connection, cancellationToken);
        try
        {
            // Inside the transaction, because reading the catalog opens one under
            // IMPLICIT_TRANSACTIONS.
            await using var level = CreateCommand(transaction, CompatibilityLevel);
            if (
                await DriverCallCancellation.ExecuteScalarAsync(level, cancellationToken)
                is byte
                    and < MinCompatibilityLevel
                    and var found
            )
                throw new InvalidOperationException(
                    $"Table verification needs a database with compatibility level {MinCompatibilityLevel} or higher; this one has compatibility level {found}."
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
    protected override async Task<DbCommand> DescribeAsync(
        DbTransaction transaction,
        string schema,
        string table,
        CancellationToken cancellationToken
    )
    {
        string written = await WrittenAsync(transaction, schema, table, cancellationToken);
        string named =
            NamedIndexes.Count == 0
                ? "(CAST(NULL AS sysname))"
                : string.Join(", ", NamedIndexes.Select((_, index) => $"(@named{index})"));
        var command = Command(
            transaction,
            Description
                .Replace("{3}", named, StringComparison.Ordinal)
                .Replace("{4}", written, StringComparison.Ordinal)
                .Replace(
                    "{5}",
                    ReferencedTable is null ? ""
                        : IsTemporary(table) ? DeclaredForeignKey
                        : LiveForeignKeys,
                    StringComparison.Ordinal
                ),
            schema,
            table
        );
        for (int index = 0; index < NamedIndexes.Count; index++)
            AddParameter(command, $"named{index}", NamedIndexes[index]);

        AddParameter(command, "suffix", IsTemporary(table) ? "#&$" : null);
        // A live table's own collations all count.
        AddParameter(command, "collated", IsTemporary(table) ? _collated : null);
        AddParameter(command, "expected", ObjectName(ExpectedSchema, _expectedTable));
        if (ReferencedTable is not null)
        {
            string columns = string.Join(", ", ForeignKeyColumns);
            string references = ObjectName(ReferencedSchema!, ReferencedTable);
            if (IsTemporary(table))
                AddParameter(
                    command,
                    "foreign_key",
                    $"({columns}) REFERENCES {references} ({columns})"
                );
            else
                AddParameter(command, "references", references);
        }

        return command;
    }

    // Puts each text whose names the expected table spells otherwise beside what it is in that
    // spelling, and gives what the description joins.
    private async Task<string> WrittenAsync(
        DbTransaction transaction,
        string schema,
        string table,
        CancellationToken cancellationToken
    )
    {
        IReadOnlyList<string?> texts;
        await using (var command = Command(transaction, Texts, schema, table))
            texts = await DriverRows.ReadAsync(
                command,
                row => row.IsDBNull(0) ? null : row.GetString(0),
                cancellationToken
            );

        // A session reads its own temporary table's text without the permission.
        if (texts.Contains(null))
            throw new InvalidOperationException(
                $"Table verification reads the text of checks, defaults and index filters and needs the VIEW DEFINITION permission on table {schema}.{table}."
            );

        var columns = await ColumnsAsync(transaction, texts, cancellationToken);
        (string Stored, string Written)[] changed =
        [
            .. texts
                .Distinct(StringComparer.Ordinal)
                .Select(text => (Stored: text!, Written: StoredText.Respell(text!, columns)))
                .Where(text => text.Written != text.Stored),
        ];
        if (changed.Length == 0)
            return NoneWritten;

        // Without parameters the driver sends the text as it is, and the table outlives the command.
        await using (var create = CreateCommand(transaction, CreateWritten))
            await DriverCallCancellation.ExecuteNonQueryAsync(create, cancellationToken);

        foreach (var batch in changed.Chunk(BatchSize))
        {
            string rows = string.Join(
                ", ",
                batch.Select((_, index) => $"(@stored{index}, @written{index})")
            );
            await using var insert = CreateCommand(
                transaction,
                $"INSERT #gloaming_written (stored, written) VALUES {rows}"
            );
            for (int index = 0; index < batch.Length; index++)
            {
                AddParameter(insert, $"stored{index}", batch[index].Stored);
                AddParameter(insert, $"written{index}", batch[index].Written);
            }

            await DriverCallCancellation.ExecuteNonQueryAsync(insert, cancellationToken);
        }

        return "#gloaming_written";
    }

    // For each name in the texts, the expected columns that the server holds equal to it.
    private async Task<ILookup<string, string>> ColumnsAsync(
        DbTransaction transaction,
        IReadOnlyList<string?> texts,
        CancellationToken cancellationToken
    )
    {
        List<(string Name, string Column)> pairs = [];
        var names = texts.SelectMany(text => StoredNames.Read(text!)).Select(name => name.Name);
        foreach (string[] batch in names.Distinct(StringComparer.Ordinal).Chunk(BatchSize))
        {
            string rows = string.Join(", ", batch.Select((_, index) => $"(@name{index})"));
            await using var command = CreateCommand(
                transaction,
                Columns.Replace("{0}", rows, StringComparison.Ordinal)
            );
            for (int index = 0; index < batch.Length; index++)
                AddParameter(command, $"name{index}", batch[index]);

            AddParameter(command, "expected", ObjectName(ExpectedSchema, _expectedTable));
            pairs.AddRange(
                await DriverRows.ReadAsync(
                    command,
                    row => (row.GetString(0), row.GetString(1)),
                    cancellationToken
                )
            );
        }

        return pairs.ToLookup(pair => pair.Name, pair => pair.Column, StringComparer.Ordinal);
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
        $"{(IsTemporary(table) ? "tempdb." : "")}{StoredText.Quote(schema)}.{StoredText.Quote(table)}";

    private static bool IsTemporary(string table) => table.StartsWith('#');

    [GeneratedRegex(@"(\w+) nvarchar\(\d+\) COLLATE ", RegexOptions.CultureInvariant)]
    private static partial Regex StatedCollation();
}
