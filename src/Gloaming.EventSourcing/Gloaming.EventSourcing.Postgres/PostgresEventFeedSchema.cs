using System.Globalization;
using System.Text;

namespace Gloaming.EventSourcing.Postgres;

/// <summary>Writes the SQL that installs a committed feed, for a consumer's migration.</summary>
/// <remarks>The script runs once. It is not DDL to run at startup.</remarks>
public static class PostgresEventFeedSchema
{
    /// <summary>Returns the script that installs the feed over a set of source tables.</summary>
    /// <remarks>The script locks the source tables, checks their shape, copies their existing rows
    /// as the first entries and installs capture, which runs in the writer's transaction, and a
    /// check that refuses the commit of a transaction that leaves a gap in a stream's versions or
    /// fills one later. Run the whole script in one migration transaction with source writers
    /// paused. The migration role owns the security-definer functions; runtime roles must not own
    /// these objects.</remarks>
    /// <param name="location">The feed's schema, which the consumer created, and identity.</param>
    /// <param name="sources">One to 32 sources with distinct names and tables.</param>
    /// <returns>The installation script.</returns>
    /// <exception cref="ArgumentException">The selection is empty, too large, holds a null source
    /// or repeats a name or table.</exception>
    public static string CreateFeedSql(
        EventFeedLocation location,
        IEnumerable<EventFeedSource> sources
    )
    {
        ArgumentNullException.ThrowIfNull(location);
        ArgumentNullException.ThrowIfNull(sources);

        var given = sources.ToArray();
        EventFeedSource.ValidateSelection(given);

        var selected = given
            .OrderBy(x => x.Schema, StringComparer.Ordinal)
            .ThenBy(x => x.Table, StringComparer.Ordinal)
            .ToArray();

        string head = Table(location, "feed_head");
        string entries = Table(location, "feed_entries");
        string immutable = Table(location, "reject_event_mutation");
        string checkpoints = Table(location, "projection_checkpoints");
        string next = Table(location, "require_next_version");
        var sql = new StringBuilder();
        sql.AppendLine(
            "LOCK TABLE "
                + string.Join(", ", selected.Select(SourceTable))
                + " IN ACCESS EXCLUSIVE MODE;"
        );
        sql.AppendLine(
            CultureInfo.InvariantCulture,
            $"""
            CREATE TABLE {head} (
                singleton boolean PRIMARY KEY DEFAULT true CHECK(singleton),
                protocol integer NOT NULL CHECK(protocol = 1), feed_id uuid NOT NULL,
                position bigint NOT NULL CHECK(position >= 0), last_transaction xid8 NOT NULL
            );
            CREATE TABLE {entries} (
                position bigint NOT NULL CHECK(position > 0), source text COLLATE "C" NOT NULL,
                stream_key jsonb NOT NULL CHECK(pg_catalog.jsonb_typeof(stream_key) = 'array' AND pg_catalog.pg_column_size(stream_key) <= {EventFeedSource.MaxKeyBytes}),
                version bigint NOT NULL CHECK(version > 0),
                event_key jsonb NOT NULL CHECK(pg_catalog.jsonb_typeof(event_key) = 'array' AND pg_catalog.pg_column_size(event_key) <= {EventFeedSource.MaxKeyBytes}),
                stream_sort text COLLATE "C" GENERATED ALWAYS AS (stream_key::text) STORED,
                event_sort text COLLATE "C" GENERATED ALWAYS AS (event_key::text) STORED,
                envelope jsonb NOT NULL CHECK(pg_catalog.jsonb_typeof(envelope) = 'object'),
                envelope_bytes bigint NOT NULL CHECK(envelope_bytes > 0),
                PRIMARY KEY(position, source, stream_sort, version, event_sort),
                UNIQUE(source, event_sort), UNIQUE(source, stream_sort, version)
            );
            CREATE TABLE {checkpoints} (
                name text COLLATE "C" NOT NULL, generation text COLLATE "C" NOT NULL,
                definition_id text COLLATE "C" NOT NULL, cursor text NOT NULL,
                PRIMARY KEY(name, generation)
            );
            CREATE TABLE {Table(location, "projection_active")} (
                name text COLLATE "C" PRIMARY KEY, generation text COLLATE "C" NOT NULL,
                FOREIGN KEY(name, generation) REFERENCES {checkpoints}(name, generation) ON DELETE RESTRICT
            );
            CREATE FUNCTION {immutable}() RETURNS trigger LANGUAGE plpgsql
            SET search_path = pg_catalog, pg_temp AS $g$
            BEGIN RAISE EXCEPTION 'Retained feed sources are append-only'; END $g$;
            REVOKE ALL ON FUNCTION {immutable}() FROM PUBLIC;
            """
        );

        var baseline = new List<string>(selected.Length);
        foreach (var source in selected)
        {
            string table = SourceTable(source);
            string stream = Key(source, source.StreamKeyColumns, "r");
            string version = "r." + PostgresFeedSql.Quote(source.VersionColumn);
            string nativeName = Literal(source.Name);
            string tableLiteral = Literal(table);
            string pk = string.Join(", ", source.EventKeyColumns.Select(Literal));
            sql.AppendLine(
                CultureInfo.InvariantCulture,
                $"""
                DO $g$
                BEGIN
                    IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_class c
                        WHERE c.oid = {tableLiteral}::pg_catalog.regclass AND c.relkind = 'r'
                            AND NOT c.relispartition AND NOT c.relrowsecurity
                            AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_inherits i WHERE i.inhrelid = c.oid OR i.inhparent = c.oid)
                            AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_rewrite r WHERE r.ev_class = c.oid)
                    ) THEN RAISE EXCEPTION 'Feed source requires an ordinary table without inheritance, RLS or rewrite rules'; END IF;
                    IF EXISTS (
                        SELECT 1 FROM (VALUES {Columns(source)}) c(name, type, key)
                        LEFT JOIN pg_catalog.pg_attribute a ON a.attrelid = {tableLiteral}::pg_catalog.regclass
                            AND a.attname = c.name AND a.attnum > 0 AND NOT a.attisdropped
                        WHERE a.attnum IS NULL OR (c.key AND NOT a.attnotnull) OR NOT CASE c.type
                            WHEN 'text' THEN a.atttypid IN ('text'::pg_catalog.regtype, 'varchar'::pg_catalog.regtype)
                            WHEN 'integer' THEN a.atttypid IN ('smallint'::pg_catalog.regtype, 'integer'::pg_catalog.regtype, 'bigint'::pg_catalog.regtype)
                            WHEN 'uuid' THEN a.atttypid = 'uuid'::pg_catalog.regtype
                            WHEN 'timestamp' THEN a.atttypid = 'timestamptz'::pg_catalog.regtype
                            WHEN 'json' THEN a.atttypid IN ('json'::pg_catalog.regtype, 'jsonb'::pg_catalog.regtype) ELSE false END
                    ) THEN RAISE EXCEPTION 'Feed source columns require their declared types and nonnullable keys and version'; END IF;
                    IF NOT EXISTS (
                        SELECT 1 FROM pg_catalog.pg_constraint p
                        WHERE p.conrelid = {tableLiteral}::pg_catalog.regclass AND p.contype = 'p'
                        AND (SELECT pg_catalog.array_agg(a.attname::text ORDER BY k.n) FROM pg_catalog.unnest(p.conkey) WITH ORDINALITY k(id,n)
                            JOIN pg_catalog.pg_attribute a ON a.attrelid = p.conrelid AND a.attnum = k.id) = ARRAY[{pk}]::text[]
                    ) THEN RAISE EXCEPTION 'Feed event key must be the complete primary key in declared order'; END IF;
                    IF EXISTS (SELECT 1 FROM {table} r GROUP BY {stream}
                        HAVING min({version}) <> 1 OR max({version}) <> count(*) OR count(DISTINCT {version}) <> count(*))
                    THEN RAISE EXCEPTION 'Feed baseline requires contiguous positive per-stream history'; END IF;
                END $g$;
                """
            );
            baseline.Add(
                $"SELECT {nativeName}::text source, {stream} stream_key, {version} version, {Key(source, source.EventKeyColumns, "r")} event_key, {Envelope(source, "r")} envelope FROM {table} r"
            );

            // A distinct function per explicit binding avoids dynamically interpreted column expressions.
            string function = Table(
                location,
                "capture_" + Array.IndexOf(selected, source).ToString(CultureInfo.InvariantCulture)
            );
            sql.AppendLine(
                CultureInfo.InvariantCulture,
                $"""
                CREATE FUNCTION {function}() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER
                SET search_path = pg_catalog, pg_temp AS $g$
                DECLARE batch bigint; captured jsonb := {Envelope(source, "NEW")};
                BEGIN
                    UPDATE {head} SET position = CASE WHEN last_transaction = pg_catalog.pg_current_xact_id()
                            THEN position ELSE position + 1 END,
                        last_transaction = pg_catalog.pg_current_xact_id()
                    WHERE singleton RETURNING position INTO STRICT batch;
                    INSERT INTO {entries}(position, source, stream_key, version, event_key, envelope, envelope_bytes)
                    VALUES(batch, {nativeName}, {Key(source, source.StreamKeyColumns, "NEW")},
                        NEW.{PostgresFeedSql.Quote(source.VersionColumn)}, {Key(
                    source,
                    source.EventKeyColumns,
                    "NEW"
                )}, captured, {Bytes("captured")});
                    RETURN NEW;
                END $g$;
                REVOKE ALL ON FUNCTION {function}() FROM PUBLIC;
                CREATE TRIGGER gloaming_feed_capture AFTER INSERT ON {table}
                    FOR EACH ROW EXECUTE FUNCTION {function}();
                CREATE TRIGGER gloaming_feed_immutable BEFORE UPDATE OR DELETE OR TRUNCATE ON {table}
                    FOR EACH STATEMENT EXECUTE FUNCTION {immutable}();
                """
            );
        }

        // The baseline gives each existing row its own position, in the order readers deliver one
        // position's rows, so a cursor anywhere in it bounds the next read by position. The head
        // starts at the last baseline position. With no existing rows, position 1 stays empty, so
        // Start can advance past the empty baseline at once.
        sql.AppendLine(
            CultureInfo.InvariantCulture,
            $"""
            INSERT INTO {entries}(position, source, stream_key, version, event_key, envelope, envelope_bytes)
            SELECT pg_catalog.row_number() OVER (ORDER BY b.source COLLATE "C", b.stream_key::text COLLATE "C",
                    b.version, b.event_key::text COLLATE "C"),
                b.source, b.stream_key, b.version, b.event_key, b.envelope, {Bytes("b.envelope")}
            FROM ({string.Join(" UNION ALL ", baseline)}) b;
            INSERT INTO {head} SELECT true, 1, '{location.FeedId:D}', GREATEST(pg_catalog.count(*), 1),
                pg_catalog.pg_current_xact_id() FROM {entries};
            """
        );

        // The check waits for the commit, because a transaction can insert a stream's versions in
        // any order: they share a position and are read by version. EF does so when an event refers
        // to a row that the same save adds. The transaction holds the head row by then, so no other
        // writer changes what the check reads. A session keeps the plans of the two lookups, also
        // those it made while the feed had a few rows and every plan looked equally cheap. Only the
        // unique index gives the order that each lookup asks for. Every other plan has to sort, so
        // the function turns sorting off. Created last, the trigger skips the baseline.
        sql.AppendLine(
            CultureInfo.InvariantCulture,
            $"""
            CREATE FUNCTION {next}() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER
            SET search_path = pg_catalog, pg_temp SET enable_sort = off AS $g$
            BEGIN
                IF coalesce((SELECT e.version FROM {entries} e
                        WHERE e.source = NEW.source AND e.stream_sort = NEW.stream_sort AND e.version < NEW.version
                        ORDER BY e.version DESC LIMIT 1), 0) <> NEW.version - 1
                    OR (SELECT e.position FROM {entries} e
                        WHERE e.source = NEW.source AND e.stream_sort = NEW.stream_sort AND e.version > NEW.version
                        ORDER BY e.version LIMIT 1) < NEW.position
                THEN RAISE EXCEPTION 'Feed capture requires each stream''s next version'; END IF;
                RETURN NULL;
            END $g$;
            REVOKE ALL ON FUNCTION {next}() FROM PUBLIC;
            CREATE CONSTRAINT TRIGGER gloaming_feed_version AFTER INSERT ON {entries}
                DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION {next}();
            """
        );
        return sql.ToString();
    }

    private static string Table(EventFeedLocation location, string table) =>
        PostgresFeedSql.Table(location.Schema, table);

    private static string SourceTable(EventFeedSource source) =>
        PostgresFeedSql.Table(source.Schema, source.Table);

    // Envelope bytes are the UTF-8 length of the stored JSON text, whatever the server encoding.
    private static string Bytes(string envelope) =>
        $"pg_catalog.octet_length(pg_catalog.convert_to({envelope}::text, 'UTF8'))";

    // One row per declared column for the shape check: name, type and whether it is a key or the
    // version, which must be nonnullable.
    private static string Columns(EventFeedSource source) =>
        string.Join(
            ", ",
            source.Columns.Select(column =>
                $"({Literal(column.Name)}, {Literal(TypeName(column.Type))}, {(source.RequiresValue(column.Name) ? "true" : "false")})"
            )
        );

    private static string TypeName(EventFeedColumnType type) =>
        type switch
        {
            EventFeedColumnType.Text => "text",
            EventFeedColumnType.WholeNumber => "integer",
            EventFeedColumnType.Uuid => "uuid",
            EventFeedColumnType.Timestamp => "timestamp",
            _ => "json",
        };

    private static string Key(EventFeedSource source, IEnumerable<string> columns, string row) =>
        "pg_catalog.jsonb_build_array("
        + string.Join(
            ", ",
            columns.Select(name => Value(source.Columns.First(c => c.Name == name), row))
        )
        + ")";

    private static string Envelope(EventFeedSource source, string row) =>
        "pg_catalog.jsonb_build_object("
        + string.Join(
            ", ",
            source.Columns.Select(column => Literal(column.Name) + ", " + Value(column, row))
        )
        + ")";

    // The canonical rendering of one value: text, integers, UUIDs and JSON are jsonb's own;
    // timestamps become UTC text with six fractional digits.
    private static string Value(EventFeedColumn column, string row)
    {
        string value = row + "." + PostgresFeedSql.Quote(column.Name);
        return column.Type == EventFeedColumnType.Timestamp
            ? $"""pg_catalog.to_char({value} AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS.US"Z"')"""
            : value;
    }

    private static string Literal(string value) => "'" + value.Replace("'", "''") + "'";
}
