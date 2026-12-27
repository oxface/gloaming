namespace Gloaming.Samples.Messaging.Dapper;

// The module's own migration, run by whatever applies its SQL scripts (DbUp, a deployment
// step); Gloaming runs no DDL. The outbox and inbox statements are the literal text that
// PostgresMessagingSchema.CreateOutboxTableSql(Billing.OutboxTable) and
// CreateInboxTableSql(Billing.InboxTable) returned, copied here so that a later Gloaming release
// never changes an applied migration.
public static class BillingMigration
{
    public const string Sql = """
        CREATE SCHEMA billing;

        CREATE TABLE billing.invoices (id uuid PRIMARY KEY, amount numeric(12, 2) NOT NULL);

        CREATE TABLE "billing"."outbox" (
            message_id uuid NOT NULL,
            route_key character varying(256) COLLATE "C" NOT NULL,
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
        CREATE INDEX ON "billing"."outbox" (available_at, queued_at, message_id) WHERE dispatched_at IS NULL AND dead_lettered_at IS NULL;
        CREATE INDEX ON "billing"."outbox" (route_key, dead_lettered_at, message_id) WHERE dispatched_at IS NULL AND dead_lettered_at IS NOT NULL;
        CREATE INDEX ON "billing"."outbox" (route_key, dispatched_at, message_id) WHERE dispatched_at IS NOT NULL;
        CREATE TABLE "billing"."inbox" (
            subscription_key character varying(256) COLLATE "C" NOT NULL,
            producer_key character varying(256) COLLATE "C" NOT NULL,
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
        CREATE INDEX ON "billing"."inbox" (subscription_key, available_at, received_at) WHERE processed_at IS NULL AND dead_lettered_at IS NULL;
        CREATE INDEX ON "billing"."inbox" (subscription_key, producer_key, dead_lettered_at, message_id) WHERE processed_at IS NULL AND dead_lettered_at IS NOT NULL;
        CREATE INDEX ON "billing"."inbox" (subscription_key, producer_key, processed_at, message_id) WHERE processed_at IS NOT NULL AND dead_lettered_at IS NULL;
        """;
}
