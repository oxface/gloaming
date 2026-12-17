namespace Gloaming.Messaging.Postgres;

/// <summary>The PostgreSQL DDL of the provided outbox and inbox tables, as text.</summary>
/// <remarks>
/// Copy the text into a migration or script you own, such as <c>migrationBuilder.Sql(...)</c> in an EF
/// migration or a DbUp script; nothing here runs it. The schema must already exist. The statements
/// create the table with its database-clock defaults and check constraints and the indexes the
/// operations rely on: pending claims, dead-letter reads and retention. Primary keys and indexes take
/// PostgreSQL's default names, which derive from the table name. Grants and row-level security stay
/// the consumer's.
/// </remarks>
public static class PostgresMessagingSchema
{
    /// <summary>The DDL of one outbox table.</summary>
    /// <param name="table">The outbox table.</param>
    /// <returns>A CREATE TABLE statement followed by three CREATE INDEX statements.</returns>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes.</exception>
    public static string CreateOutboxTableSql(StorageTable table)
    {
        string quoted = PostgresSql.Quote(table);
        return $"""
            CREATE TABLE {quoted} (
                message_id uuid NOT NULL,
                destination text NOT NULL,
                message_name text NOT NULL,
                schema_version integer NOT NULL,
                payload jsonb NOT NULL,
                tenant_key text,
                correlation_id text,
                causation_id text,
                trace_parent text,
                trace_state text,
                queued_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
                available_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
                dispatched_at timestamp with time zone,
                lease_token uuid,
                lease_until timestamp with time zone,
                attempts bigint NOT NULL,
                revision bigint NOT NULL DEFAULT 0,
                failure_count bigint NOT NULL DEFAULT 0,
                failures_since_redrive bigint NOT NULL DEFAULT 0,
                last_failed_at timestamp with time zone,
                last_failure_code character varying(128),
                dead_lettered_at timestamp with time zone,
                redrive_count bigint NOT NULL DEFAULT 0,
                last_redriven_at timestamp with time zone,
                PRIMARY KEY (message_id),
                CONSTRAINT ck_outbox_attempts CHECK (attempts >= 0),
                CONSTRAINT ck_outbox_failure_metadata CHECK ((failure_count = 0 AND last_failed_at IS NULL AND last_failure_code IS NULL AND dead_lettered_at IS NULL) OR (failure_count > 0 AND last_failed_at IS NOT NULL AND last_failure_code IS NOT NULL AND length(btrim(last_failure_code)) > 0)),
                CONSTRAINT ck_outbox_lease CHECK ((lease_token IS NULL) = (lease_until IS NULL)),
                CONSTRAINT ck_outbox_recovery_counts CHECK (revision >= 0 AND failure_count >= 0 AND failures_since_redrive >= 0 AND failures_since_redrive <= failure_count AND failure_count <= attempts AND redrive_count >= 0),
                CONSTRAINT ck_outbox_recovery_state CHECK ((dispatched_at IS NULL OR dead_lettered_at IS NULL) AND ((dispatched_at IS NULL AND dead_lettered_at IS NULL) OR lease_token IS NULL)),
                CONSTRAINT ck_outbox_redrive_metadata CHECK ((redrive_count = 0 AND last_redriven_at IS NULL) OR (redrive_count > 0 AND last_redriven_at IS NOT NULL)),
                CONSTRAINT ck_outbox_schema CHECK (schema_version > 0)
            );
            CREATE INDEX ON {quoted} (available_at, lease_until, message_id) WHERE dispatched_at IS NULL AND dead_lettered_at IS NULL;
            CREATE INDEX ON {quoted} (destination, dead_lettered_at, message_id) WHERE dispatched_at IS NULL AND dead_lettered_at IS NOT NULL;
            CREATE INDEX ON {quoted} (destination, dispatched_at, message_id) WHERE dispatched_at IS NOT NULL;
            """;
    }

    /// <summary>The DDL of one inbox table.</summary>
    /// <param name="table">The inbox table.</param>
    /// <returns>A CREATE TABLE statement followed by three CREATE INDEX statements.</returns>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes.</exception>
    public static string CreateInboxTableSql(StorageTable table)
    {
        string quoted = PostgresSql.Quote(table);
        return $"""
            CREATE TABLE {quoted} (
                subscription_key text NOT NULL,
                producer_key text NOT NULL,
                message_id uuid NOT NULL,
                receipt_id uuid NOT NULL DEFAULT gen_random_uuid(),
                message_name text NOT NULL,
                schema_version integer NOT NULL,
                payload jsonb NOT NULL,
                tenant_key text,
                correlation_id text,
                causation_id text,
                trace_parent text,
                trace_state text,
                received_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
                available_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
                processed_at timestamp with time zone,
                revision bigint NOT NULL DEFAULT 0,
                failure_count bigint NOT NULL DEFAULT 0,
                failures_since_redrive bigint NOT NULL DEFAULT 0,
                last_failed_at timestamp with time zone,
                last_failure_code character varying(128),
                dead_lettered_at timestamp with time zone,
                redrive_count bigint NOT NULL DEFAULT 0,
                last_redriven_at timestamp with time zone,
                PRIMARY KEY (subscription_key, producer_key, message_id),
                CONSTRAINT ck_inbox_failure_metadata CHECK ((failure_count = 0 AND last_failed_at IS NULL AND last_failure_code IS NULL AND dead_lettered_at IS NULL) OR (failure_count > 0 AND last_failed_at IS NOT NULL AND last_failure_code IS NOT NULL AND length(btrim(last_failure_code)) > 0)),
                CONSTRAINT ck_inbox_receipt CHECK (receipt_id <> '00000000-0000-0000-0000-000000000000'::uuid),
                CONSTRAINT ck_inbox_recovery_counts CHECK (revision >= 0 AND failure_count >= 0 AND failures_since_redrive >= 0 AND failures_since_redrive <= failure_count AND redrive_count >= 0),
                CONSTRAINT ck_inbox_recovery_state CHECK (processed_at IS NULL OR dead_lettered_at IS NULL),
                CONSTRAINT ck_inbox_redrive_metadata CHECK ((redrive_count = 0 AND last_redriven_at IS NULL) OR (redrive_count > 0 AND last_redriven_at IS NOT NULL)),
                CONSTRAINT ck_inbox_schema CHECK (schema_version > 0)
            );
            CREATE INDEX ON {quoted} (subscription_key, available_at, received_at) WHERE processed_at IS NULL AND dead_lettered_at IS NULL;
            CREATE INDEX ON {quoted} (subscription_key, producer_key, dead_lettered_at, message_id) WHERE processed_at IS NULL AND dead_lettered_at IS NOT NULL;
            CREATE INDEX ON {quoted} (subscription_key, producer_key, processed_at, message_id) WHERE processed_at IS NOT NULL AND dead_lettered_at IS NULL;
            """;
    }
}
