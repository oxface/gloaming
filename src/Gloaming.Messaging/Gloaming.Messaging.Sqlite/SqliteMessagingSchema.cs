namespace Gloaming.Messaging.Sqlite;

/// <summary>The SQLite DDL of the provided outbox and inbox tables, as text.</summary>
/// <remarks>
/// Copy the text into a migration or script you own, such as <c>migrationBuilder.Sql(...)</c> in an EF
/// migration or a DbUp script; nothing here runs it. A table's schema is a database name on the
/// connection: <c>main</c>, <c>temp</c> or an attached database. The statements create a
/// <c>STRICT</c> table with GUIDs as lowercase text, times as integer Unix milliseconds from the host
/// clock, JSON payloads as text checked with <c>json_valid</c>, check constraints, and the indexes the
/// operations rely on: pending claims, dead-letter reads and retention. The indexes are named after the
/// table with the suffixes <c>_pending</c>, <c>_dead_letters</c> and <c>_completed</c> (outbox) or
/// <c>_processed</c> (inbox). Journal mode, such as WAL, stays the consumer's.
/// </remarks>
public static class SqliteMessagingSchema
{
    /// <summary>The DDL of one outbox table.</summary>
    /// <param name="table">The outbox table.</param>
    /// <returns>A CREATE TABLE statement followed by three CREATE INDEX statements.</returns>
    public static string CreateOutboxTableSql(StorageTable table)
    {
        string quoted = SqliteSql.Quote(table);
        string name = SqliteSql.Identifier(table.Name);
        return $"""
            CREATE TABLE {quoted} (
                message_id TEXT NOT NULL PRIMARY KEY,
                destination TEXT NOT NULL,
                message_name TEXT NOT NULL,
                schema_version INTEGER NOT NULL,
                payload TEXT NOT NULL,
                tenant_key TEXT,
                correlation_id TEXT,
                causation_id TEXT,
                trace_parent TEXT,
                trace_state TEXT,
                queued_at INTEGER NOT NULL DEFAULT ({SqliteSql.Now}),
                available_at INTEGER NOT NULL DEFAULT ({SqliteSql.Now}),
                dispatched_at INTEGER,
                lease_token TEXT,
                lease_until INTEGER,
                attempts INTEGER NOT NULL,
                revision INTEGER NOT NULL DEFAULT 0,
                failure_count INTEGER NOT NULL DEFAULT 0,
                failures_since_redrive INTEGER NOT NULL DEFAULT 0,
                last_failed_at INTEGER,
                last_failure_code TEXT,
                dead_lettered_at INTEGER,
                redrive_count INTEGER NOT NULL DEFAULT 0,
                last_redriven_at INTEGER,
                CONSTRAINT ck_outbox_attempts CHECK (attempts >= 0),
                CONSTRAINT ck_outbox_failure_metadata CHECK ((failure_count = 0 AND last_failed_at IS NULL AND last_failure_code IS NULL AND dead_lettered_at IS NULL) OR (failure_count > 0 AND last_failed_at IS NOT NULL AND last_failure_code IS NOT NULL AND length(trim(last_failure_code, ' ')) > 0 AND length(last_failure_code) <= 128)),
                CONSTRAINT ck_outbox_lease CHECK ((lease_token IS NULL) = (lease_until IS NULL)),
                CONSTRAINT ck_outbox_payload CHECK (json_valid(payload)),
                CONSTRAINT ck_outbox_recovery_counts CHECK (revision >= 0 AND failure_count >= 0 AND failures_since_redrive >= 0 AND failures_since_redrive <= failure_count AND failure_count <= attempts AND redrive_count >= 0),
                CONSTRAINT ck_outbox_recovery_state CHECK ((dispatched_at IS NULL OR dead_lettered_at IS NULL) AND ((dispatched_at IS NULL AND dead_lettered_at IS NULL) OR lease_token IS NULL)),
                CONSTRAINT ck_outbox_redrive_metadata CHECK ((redrive_count = 0 AND last_redriven_at IS NULL) OR (redrive_count > 0 AND last_redriven_at IS NOT NULL)),
                CONSTRAINT ck_outbox_schema CHECK (schema_version > 0)
            ) STRICT;
            CREATE INDEX {SqliteSql.Index(
                table,
                "pending"
            )} ON {name} (available_at, queued_at, message_id) WHERE dispatched_at IS NULL AND dead_lettered_at IS NULL;
            CREATE INDEX {SqliteSql.Index(
                table,
                "dead_letters"
            )} ON {name} (destination, dead_lettered_at, message_id) WHERE dispatched_at IS NULL AND dead_lettered_at IS NOT NULL;
            CREATE INDEX {SqliteSql.Index(
                table,
                "completed"
            )} ON {name} (destination, dispatched_at, message_id) WHERE dispatched_at IS NOT NULL;
            """;
    }

    /// <summary>The DDL of one inbox table.</summary>
    /// <param name="table">The inbox table.</param>
    /// <returns>A CREATE TABLE statement followed by three CREATE INDEX statements.</returns>
    public static string CreateInboxTableSql(StorageTable table)
    {
        string quoted = SqliteSql.Quote(table);
        string name = SqliteSql.Identifier(table.Name);
        return $"""
            CREATE TABLE {quoted} (
                subscription_key TEXT NOT NULL,
                producer_key TEXT NOT NULL,
                message_id TEXT NOT NULL,
                receipt_id TEXT NOT NULL,
                message_name TEXT NOT NULL,
                schema_version INTEGER NOT NULL,
                payload TEXT NOT NULL,
                tenant_key TEXT,
                correlation_id TEXT,
                causation_id TEXT,
                trace_parent TEXT,
                trace_state TEXT,
                received_at INTEGER NOT NULL DEFAULT ({SqliteSql.Now}),
                available_at INTEGER NOT NULL DEFAULT ({SqliteSql.Now}),
                processed_at INTEGER,
                revision INTEGER NOT NULL DEFAULT 0,
                failure_count INTEGER NOT NULL DEFAULT 0,
                failures_since_redrive INTEGER NOT NULL DEFAULT 0,
                last_failed_at INTEGER,
                last_failure_code TEXT,
                dead_lettered_at INTEGER,
                redrive_count INTEGER NOT NULL DEFAULT 0,
                last_redriven_at INTEGER,
                PRIMARY KEY (subscription_key, producer_key, message_id),
                CONSTRAINT ck_inbox_failure_metadata CHECK ((failure_count = 0 AND last_failed_at IS NULL AND last_failure_code IS NULL AND dead_lettered_at IS NULL) OR (failure_count > 0 AND last_failed_at IS NOT NULL AND last_failure_code IS NOT NULL AND length(trim(last_failure_code, ' ')) > 0 AND length(last_failure_code) <= 128)),
                CONSTRAINT ck_inbox_payload CHECK (json_valid(payload)),
                CONSTRAINT ck_inbox_receipt CHECK (receipt_id <> '00000000-0000-0000-0000-000000000000'),
                CONSTRAINT ck_inbox_recovery_counts CHECK (revision >= 0 AND failure_count >= 0 AND failures_since_redrive >= 0 AND failures_since_redrive <= failure_count AND redrive_count >= 0),
                CONSTRAINT ck_inbox_recovery_state CHECK (processed_at IS NULL OR dead_lettered_at IS NULL),
                CONSTRAINT ck_inbox_redrive_metadata CHECK ((redrive_count = 0 AND last_redriven_at IS NULL) OR (redrive_count > 0 AND last_redriven_at IS NOT NULL)),
                CONSTRAINT ck_inbox_schema CHECK (schema_version > 0)
            ) STRICT;
            CREATE INDEX {SqliteSql.Index(
                table,
                "pending"
            )} ON {name} (subscription_key, available_at, received_at) WHERE processed_at IS NULL AND dead_lettered_at IS NULL;
            CREATE INDEX {SqliteSql.Index(
                table,
                "dead_letters"
            )} ON {name} (subscription_key, producer_key, dead_lettered_at, message_id) WHERE processed_at IS NULL AND dead_lettered_at IS NOT NULL;
            CREATE INDEX {SqliteSql.Index(
                table,
                "processed"
            )} ON {name} (subscription_key, producer_key, processed_at, message_id) WHERE processed_at IS NOT NULL AND dead_lettered_at IS NULL;
            """;
    }
}
