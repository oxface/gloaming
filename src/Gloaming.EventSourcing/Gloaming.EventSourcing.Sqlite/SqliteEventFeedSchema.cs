using System.Globalization;
using System.Text;

namespace Gloaming.EventSourcing.Sqlite;

/// <summary>Produces reviewed, one-time SQL for a consumer-owned migration, never startup DDL.</summary>
public static class SqliteEventFeedSchema
{
    /// <summary>The most sources one feed captures.</summary>
    /// <remarks>Policy, not a database limit.</remarks>
    public const int MaxSources = 32;

    // Policy: SQLite has no such index limit, but PostgreSQL does, and one bound keeps the keys a
    // source can use about the same on both. SQLite measures the rendered text.
    private const int MaxKeyBytes = 512;

    private static readonly string[] Failures =
    [
        "Feed source requires an ordinary table",
        "Feed source columns require their declared types and nonnullable keys and version",
        "Feed event key must be the complete primary key in declared order",
        "Feed source rows require valid declared column values",
        "Feed baseline requires contiguous positive per-stream history",
        "Feed stream and event keys require at most 512 bytes",
        "Feed event keys must be unique per source",
    ];

    /// <summary>
    /// Checks the source tables' shape, copies a synthetic historical baseline and installs
    /// capture and append-only triggers. Execute the complete script in one migration
    /// transaction; SQLite's single writer keeps source writers out until it commits. A failed
    /// check aborts the script with its message.
    /// </summary>
    /// <param name="location">The feed's database on the connection and its identity.</param>
    /// <param name="sources">One to 32 sources with distinct names and tables, all in the feed's
    /// database: a SQLite trigger can write only tables of its own database.</param>
    /// <returns>The installation script.</returns>
    /// <exception cref="ArgumentException">The selection is empty, too large, repeats a name or
    /// table, or names a source in another database.</exception>
    public static string Create(EventFeedLocation location, IEnumerable<EventFeedSource> sources)
    {
        ArgumentNullException.ThrowIfNull(location);
        ArgumentNullException.ThrowIfNull(sources);
        var selected = sources.OrderBy(x => x.Table, StringComparer.Ordinal).ToArray();
        if (
            selected.Length is < 1 or > MaxSources
            || selected.Select(x => x.Name).Distinct(StringComparer.Ordinal).Count()
                != selected.Length
            || selected.Select(x => x.Table).Distinct(StringComparer.Ordinal).Count()
                != selected.Length
        )
            throw new ArgumentException("Select one to 32 distinct source names and tables.");

        if (selected.Any(source => source.Schema != location.Schema))
            throw new ArgumentException(
                "Place every SQLite feed source in the feed's database.",
                nameof(sources)
            );

        string schema = SqliteFeedSql.Quote(location.Schema);
        var sql = new StringBuilder();
        // A script cannot raise an error outside a trigger, so each failed check inserts its
        // number into a temporary table whose triggers abort with the check's message.
        sql.AppendLine("CREATE TEMP TABLE gloaming_feed_install(failure INTEGER NOT NULL);");
        for (int failure = 1; failure <= Failures.Length; failure++)
            sql.AppendLine(
                CultureInfo.InvariantCulture,
                $"CREATE TEMP TRIGGER gloaming_feed_install_{failure} BEFORE INSERT ON gloaming_feed_install WHEN NEW.failure = {failure} BEGIN SELECT RAISE(ABORT, {Literal(Failures[failure - 1])}); END;"
            );

        var baseline = new List<string>(selected.Length);
        foreach (var source in selected)
        {
            string table = SqliteFeedSql.Table(source.Schema, source.Table);
            string tableName = Literal(source.Table);
            string schemaName = Literal(source.Schema);
            string info = $"pragma_table_info({tableName}, {schemaName})";
            string version = "r." + SqliteFeedSql.Quote(source.VersionColumn);
            string stream = Key(source, source.StreamKeyColumns, "r");
            string eventKey = Key(source, source.EventKeyColumns, "r");
            sql.AppendLine(
                CultureInfo.InvariantCulture,
                $"""
                INSERT INTO temp.gloaming_feed_install SELECT 1 WHERE NOT EXISTS (SELECT 1 FROM {schema}.sqlite_schema
                    WHERE type = 'table' AND name = {tableName} AND sql NOT LIKE 'CREATE VIRTUAL %');
                INSERT INTO temp.gloaming_feed_install SELECT 2 WHERE EXISTS (SELECT 1 FROM (VALUES {Columns(source)}) c
                    LEFT JOIN {info} p ON p.name = c.column1
                    WHERE p.name IS NULL OR (c.column3 AND NOT p."notnull") OR NOT CASE c.column2
                        WHEN 'integer' THEN instr(upper(p.type), 'INT') > 0
                        ELSE instr(upper(p.type), 'INT') = 0 AND (instr(upper(p.type), 'CHAR') > 0
                            OR instr(upper(p.type), 'CLOB') > 0 OR instr(upper(p.type), 'TEXT') > 0) END);
                INSERT INTO temp.gloaming_feed_install SELECT 3 WHERE (SELECT count(*) FROM {info} WHERE pk > 0) <> {source.EventKeyColumns.Count}
                    {string.Concat(
                    source.EventKeyColumns.Select(
                        (column, index) =>
                            $" OR (SELECT pk FROM {info} WHERE name = {Literal(column)}) IS NOT {index + 1}"
                    )
                )};
                INSERT INTO temp.gloaming_feed_install SELECT 4 WHERE EXISTS (SELECT 1 FROM {table} r WHERE NOT ({Valid(source, "r")}));
                INSERT INTO temp.gloaming_feed_install SELECT 5 WHERE EXISTS (SELECT 1 FROM {table} r GROUP BY {stream}
                    HAVING min({version}) <> 1 OR max({version}) <> count(*) OR count(DISTINCT {version}) <> count(*));
                INSERT INTO temp.gloaming_feed_install SELECT 6 WHERE EXISTS (SELECT 1 FROM {table} r WHERE {Oversized(stream, eventKey)});
                INSERT INTO temp.gloaming_feed_install SELECT 7 WHERE EXISTS (SELECT 1 FROM {table} r GROUP BY {eventKey} HAVING count(*) > 1);
                """
            );
            baseline.Add(
                $"SELECT {Literal(source.Name)} source, {stream} stream_key, {version} version, {eventKey} event_key, {Envelope(source, "r")} envelope FROM {table} r"
            );
        }

        sql.AppendLine(
            CultureInfo.InvariantCulture,
            $"""
            DROP TABLE temp.gloaming_feed_install;
            CREATE TABLE {schema}."feed_head" (
                singleton INTEGER PRIMARY KEY CHECK(singleton = 1),
                protocol INTEGER NOT NULL CHECK(protocol = 1), feed_id TEXT NOT NULL,
                position INTEGER NOT NULL CHECK(position >= 0)
            ) STRICT;
            CREATE TABLE {schema}."feed_entries" (
                position INTEGER PRIMARY KEY CHECK(position > 0), source TEXT NOT NULL,
                stream_key TEXT NOT NULL CHECK(json_valid(stream_key) AND json_type(stream_key) = 'array' AND length(CAST(stream_key AS BLOB)) <= {MaxKeyBytes}),
                version INTEGER NOT NULL CHECK(version > 0),
                event_key TEXT NOT NULL CHECK(json_valid(event_key) AND json_type(event_key) = 'array' AND length(CAST(event_key AS BLOB)) <= {MaxKeyBytes}),
                envelope TEXT NOT NULL CHECK(json_valid(envelope) AND json_type(envelope) = 'object'),
                envelope_bytes INTEGER NOT NULL CHECK(envelope_bytes > 0),
                UNIQUE(source, event_key), UNIQUE(source, stream_key, version)
            ) STRICT;
            CREATE TABLE {schema}."projection_checkpoints" (
                name TEXT NOT NULL, generation TEXT NOT NULL, definition TEXT NOT NULL, cursor TEXT NOT NULL,
                PRIMARY KEY(name, generation)
            ) STRICT;
            CREATE TABLE {schema}."projection_active" (
                name TEXT NOT NULL PRIMARY KEY, generation TEXT NOT NULL,
                FOREIGN KEY(name, generation) REFERENCES "projection_checkpoints"(name, generation) ON DELETE RESTRICT
            ) STRICT;
            """
        );

        foreach (var source in selected)
        {
            string index = Array.IndexOf(selected, source).ToString(CultureInfo.InvariantCulture);
            string table = SqliteFeedSql.Quote(source.Table);
            string name = Literal(source.Name);
            string version = "NEW." + SqliteFeedSql.Quote(source.VersionColumn);
            string stream = Key(source, source.StreamKeyColumns, "NEW");
            string eventKey = Key(source, source.EventKeyColumns, "NEW");
            // Trigger bodies name tables without a schema: they resolve in the trigger's database.
            // Without transaction identity each row gets its own position, so a stream's rows
            // must arrive in version order: capture refuses any other. A writer's INSERT OR
            // IGNORE or OR FAIL also governs the constraints of the trigger's own insert, which
            // could then skip the entry yet keep the source row. So each entry constraint that a
            // valid row can violate (key sizes, the stream's version, the event key) is checked
            // first with RAISE(ABORT), which undoes the whole statement under any conflict policy.
            sql.AppendLine(
                CultureInfo.InvariantCulture,
                $"""
                CREATE TRIGGER {schema}."gloaming_feed_capture_{index}" AFTER INSERT ON {table} BEGIN
                    SELECT RAISE(ABORT, {Literal(Failures[3])}) WHERE NOT ({Valid(source, "NEW")});
                    SELECT RAISE(ABORT, {Literal(Failures[5])}) WHERE {Oversized(stream, eventKey)};
                    SELECT RAISE(ABORT, 'Feed capture requires each stream''s next version') WHERE {version} IS NOT 1 + coalesce(
                        (SELECT max(version) FROM "feed_entries" WHERE source = {name} AND stream_key = {stream}), 0);
                    SELECT RAISE(ABORT, {Literal(Failures[6])}) WHERE EXISTS (
                        SELECT 1 FROM "feed_entries" WHERE source = {name} AND event_key = {eventKey});
                    UPDATE "feed_head" SET position = position + 1 WHERE singleton = 1;
                    INSERT INTO "feed_entries"(position, source, stream_key, version, event_key, envelope, envelope_bytes)
                    SELECT h.position, {name}, {stream}, {version}, {eventKey},
                        e.envelope, length(CAST(e.envelope AS BLOB))
                    FROM "feed_head" h, (SELECT {Envelope(
                    source,
                    "NEW"
                )} envelope) e WHERE h.singleton = 1;
                END;
                CREATE TRIGGER {schema}."gloaming_feed_update_{index}" BEFORE UPDATE ON {table}
                BEGIN SELECT RAISE(ABORT, 'Retained feed sources are append-only'); END;
                CREATE TRIGGER {schema}."gloaming_feed_delete_{index}" BEFORE DELETE ON {table}
                BEGIN SELECT RAISE(ABORT, 'Retained feed sources are append-only'); END;
                """
            );
        }

        // The baseline gives each retained row its own position in source, stream key, version
        // and event key order. The head starts at the last baseline position; no retained rows
        // leaves position 1 empty, so Start can immediately advance past the empty baseline.
        sql.AppendLine(
            CultureInfo.InvariantCulture,
            $"""
            INSERT INTO {schema}."feed_entries"(position, source, stream_key, version, event_key, envelope, envelope_bytes)
            SELECT row_number() OVER (ORDER BY b.source, b.stream_key, b.version, b.event_key),
                b.source, b.stream_key, b.version, b.event_key, b.envelope, length(CAST(b.envelope AS BLOB))
            FROM ({string.Join(" UNION ALL ", baseline)}) b;
            INSERT INTO {schema}."feed_head" SELECT 1, 1, '{location.FeedId:D}', max(count(*), 1) FROM {schema}."feed_entries";
            """
        );
        return sql.ToString();
    }

    // One row per declared column for the shape check: name, type and whether it is a key or the
    // version, which must be nonnullable.
    private static string Columns(EventFeedSource source) =>
        string.Join(
            ", ",
            source.Columns.Select(column =>
                $"({Literal(column.Name)}, {(column.Type == EventFeedColumnType.WholeNumber ? "'integer'" : "'text'")}, {(IsKey(source, column.Name) ? 1 : 0)})"
            )
        );

    private static bool IsKey(EventFeedSource source, string column) =>
        source.StreamKeyColumns.Contains(column)
        || source.EventKeyColumns.Contains(column)
        || source.VersionColumn == column;

    private static string Key(EventFeedSource source, IEnumerable<string> columns, string row) =>
        "json_array("
        + string.Join(
            ", ",
            columns.Select(name => Value(source.Columns.First(c => c.Name == name), row))
        )
        + ")";

    private static string Envelope(EventFeedSource source, string row) =>
        "json_object("
        + string.Join(
            ", ",
            source.Columns.Select(column => Literal(column.Name) + ", " + Value(column, row))
        )
        + ")";

    // The entries table's key limit, in UTF-8 bytes of each rendered JSON array.
    private static string Oversized(string stream, string eventKey) =>
        $"(length(CAST({stream} AS BLOB)) > {MaxKeyBytes} OR length(CAST({eventKey} AS BLOB)) > {MaxKeyBytes})";

    // SQLite types values per row, so each declared column's stored value is checked before it
    // is rendered: a null, or a value the rendering accepts.
    private static string Valid(EventFeedSource source, string row) =>
        string.Join(
            " AND ",
            source.Columns.Select(column =>
            {
                string value = Column(column, row);
                string valid = column.Type switch
                {
                    EventFeedColumnType.WholeNumber => $"typeof({value}) = 'integer'",
                    EventFeedColumnType.Uuid =>
                        $"typeof({value}) = 'text' AND lower({value}) GLOB '{Hex(8)}-{Hex(4)}-{Hex(4)}-{Hex(4)}-{Hex(12)}'",
                    // The date-and-time part must survive a round trip: SQLite's date functions
                    // roll an impossible date or an hour of 24 over to a later instant.
                    EventFeedColumnType.Timestamp =>
                        $"typeof({value}) = 'text' AND {value} GLOB '{Digits(4)}-{Digits(2)}-{Digits(2)}[ T]{Digits(2)}:{Digits(2)}:{Digits(2)}*' AND {Timestamp(value)} IS NOT NULL"
                            + $" AND datetime(julianday(substr({value}, 1, 19))) IS replace(substr({value}, 1, 19), 'T', ' ')",
                    EventFeedColumnType.Json => $"typeof({value}) = 'text' AND json_valid({value})",
                    _ => $"typeof({value}) = 'text'",
                };
                return $"({value} IS NULL OR ({valid}))";
            })
        );

    // The canonical rendering of one value, the same text PostgreSQL produces: integers and text
    // as they are, UUIDs in lower case, JSON embedded as JSON and timestamps as UTC text with six
    // fractional digits.
    private static string Value(EventFeedColumn column, string row)
    {
        string value = Column(column, row);
        return column.Type switch
        {
            EventFeedColumnType.Uuid => $"lower({value})",
            EventFeedColumnType.Timestamp => Timestamp(value),
            EventFeedColumnType.Json => $"json({value})",
            _ => value,
        };
    }

    // Converts stored ISO 8601 text, with or without an offset (none means UTC) and with any
    // number of fractional digits, to UTC with exactly six digits, truncating finer ones. The
    // fraction is cut off before strftime, which would otherwise round it through a double.
    private static string Timestamp(string value)
    {
        string fraction = $"substr({value}, instr({value}, '.') + 1)";
        string zone = $"ltrim({fraction}, '0123456789')";
        string digits = $"substr({fraction}, 1, length({fraction}) - length({zone}))";
        return $"(CASE WHEN instr({value}, '.') = 0 THEN strftime('%Y-%m-%dT%H:%M:%S', {value}) || '.000000Z' "
            + $"ELSE strftime('%Y-%m-%dT%H:%M:%S', substr({value}, 1, instr({value}, '.') - 1) || {zone}) "
            + $"|| '.' || substr({digits} || '000000', 1, 6) || 'Z' END)";
    }

    private static string Column(EventFeedColumn column, string row) =>
        row + "." + SqliteFeedSql.Quote(column.Name);

    private static string Hex(int count) => string.Concat(Enumerable.Repeat("[0-9a-f]", count));

    private static string Digits(int count) => string.Concat(Enumerable.Repeat("[0-9]", count));

    private static string Literal(string value) => "'" + value.Replace("'", "''") + "'";
}
