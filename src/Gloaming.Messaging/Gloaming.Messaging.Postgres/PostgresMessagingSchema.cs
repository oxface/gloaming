using System.Data.Common;
using Gloaming.StorageVerification.StorageAuthoring;

namespace Gloaming.Messaging.Postgres;

/// <summary>The PostgreSQL DDL of the provided tables, as text, and the verification of live tables
/// against it.</summary>
/// <remarks>
/// Copy the text into a migration or script you own, such as <c>migrationBuilder.Sql(...)</c> in an EF
/// migration or a DbUp script; nothing here runs it. The schema must already exist. The statements
/// create the table with its database-clock defaults and check constraints and the indexes the
/// operations rely on: pending claims, dead-letter reads, retention and release. Primary keys and
/// indexes take PostgreSQL's default names, which derive from the table name. Grants and row-level security stay
/// the consumer's.
/// <para>
/// Each <c>Verify…</c> method compares a live table with a temporary one that it creates from the
/// same text, in a transaction that it always rolls back. Nothing calls it for you. It looks from the
/// text to the live table: it reports what the text has and the table lacks or has differently, and
/// of what the table has in addition only a column that is <c>NOT NULL</c> without a default. It
/// accepts a <c>tenant_key</c> tightened to <c>NOT NULL</c> and compares no constraint or index name.
/// It sees no grants, policies, triggers or rows. It needs <c>TEMPORARY</c> on the database and no
/// right on the table.
/// </para>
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
            CREATE INDEX ON {quoted} (available_at, queued_at, message_id) WHERE dispatched_at IS NULL AND dead_lettered_at IS NULL;
            CREATE INDEX ON {quoted} (route_key, dead_lettered_at, message_id) WHERE dispatched_at IS NULL AND dead_lettered_at IS NOT NULL;
            CREATE INDEX ON {quoted} (route_key, dispatched_at, message_id) WHERE dispatched_at IS NOT NULL;
            """;
    }

    /// <summary>Verifies that a live outbox table has everything the DDL of
    /// <see cref="CreateOutboxTableSql"/> gives it.</summary>
    /// <param name="connection">An open connection with no transaction on it, neither one begun
    /// through the driver nor one begun with SQL text.</param>
    /// <param name="table">The live outbox table.</param>
    /// <param name="cancellationToken">Cancels the comparison.</param>
    /// <returns>A task that completes when the table lacks nothing.</returns>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes.</exception>
    /// <exception cref="InvalidOperationException">The table differs, and the message lists every
    /// difference; or the connection has a transaction, is not open, is read-only or lacks
    /// <c>TEMPORARY</c> on the database; or an ambient transaction is current.</exception>
    /// <exception cref="DbException">PostgreSQL refused a statement.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the comparison
    /// completed.</exception>
    public static Task VerifyOutboxTableAsync(
        DbConnection connection,
        StorageTable table,
        CancellationToken cancellationToken = default
    ) =>
        StorageVerifications.VerifyAsync(
            [PostgresMessagingTables.Outbox(table)],
            connection,
            cancellationToken
        );

    /// <summary>The DDL of one inbox table.</summary>
    /// <param name="table">The inbox table.</param>
    /// <returns>A CREATE TABLE statement followed by three CREATE INDEX statements.</returns>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes.</exception>
    public static string CreateInboxTableSql(StorageTable table)
    {
        string quoted = PostgresSql.Quote(table);
        return $"""
            CREATE TABLE {quoted} (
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
            CREATE INDEX ON {quoted} (subscription_key, available_at, received_at) WHERE processed_at IS NULL AND dead_lettered_at IS NULL;
            CREATE INDEX ON {quoted} (subscription_key, producer_key, dead_lettered_at, message_id) WHERE processed_at IS NULL AND dead_lettered_at IS NOT NULL;
            CREATE INDEX ON {quoted} (subscription_key, producer_key, processed_at, message_id) WHERE processed_at IS NOT NULL AND dead_lettered_at IS NULL;
            """;
    }

    /// <summary>Verifies that a live inbox table has everything the DDL of
    /// <see cref="CreateInboxTableSql"/> gives it.</summary>
    /// <param name="connection">An open connection with no transaction on it, neither one begun
    /// through the driver nor one begun with SQL text.</param>
    /// <param name="table">The live inbox table.</param>
    /// <param name="cancellationToken">Cancels the comparison.</param>
    /// <returns>A task that completes when the table lacks nothing.</returns>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes.</exception>
    /// <exception cref="InvalidOperationException">The table differs, and the message lists every
    /// difference; or the connection has a transaction, is not open, is read-only or lacks
    /// <c>TEMPORARY</c> on the database; or an ambient transaction is current.</exception>
    /// <exception cref="DbException">PostgreSQL refused a statement.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the comparison
    /// completed.</exception>
    public static Task VerifyInboxTableAsync(
        DbConnection connection,
        StorageTable table,
        CancellationToken cancellationToken = default
    ) =>
        StorageVerifications.VerifyAsync(
            [PostgresMessagingTables.Inbox(table)],
            connection,
            cancellationToken
        );

    /// <summary>The DDL of one due-intent table.</summary>
    /// <param name="table">The due-intent table.</param>
    /// <returns>A CREATE TABLE statement followed by three CREATE INDEX statements.</returns>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes.</exception>
    public static string CreateDueIntentTableSql(StorageTable table)
    {
        string quoted = PostgresSql.Quote(table);
        return $"""
            CREATE TABLE {quoted} (
                scope_key character varying(256) COLLATE "C" NOT NULL,
                schedule_id uuid NOT NULL,
                occurrence_id uuid NOT NULL,
                due_at timestamp with time zone NOT NULL,
                state integer NOT NULL,
                closed_at timestamp with time zone,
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
                PRIMARY KEY (scope_key, schedule_id, occurrence_id),
                CONSTRAINT ck_due_intent_closed CHECK ((state = 1) = (closed_at IS NULL)),
                CONSTRAINT ck_due_intent_schema CHECK (schema_version > 0),
                CONSTRAINT ck_due_intent_state CHECK (state IN (1, 2, 3))
            );
            CREATE UNIQUE INDEX ON {quoted} (message_id);
            CREATE INDEX ON {quoted} (scope_key, due_at, schedule_id, occurrence_id) WHERE state = 1;
            CREATE INDEX ON {quoted} (scope_key, closed_at, schedule_id, occurrence_id) WHERE closed_at IS NOT NULL;
            """;
    }

    /// <summary>Verifies that a live due-intent table has everything the DDL of
    /// <see cref="CreateDueIntentTableSql"/> gives it.</summary>
    /// <param name="connection">An open connection with no transaction on it, neither one begun
    /// through the driver nor one begun with SQL text.</param>
    /// <param name="table">The live due-intent table.</param>
    /// <param name="cancellationToken">Cancels the comparison.</param>
    /// <returns>A task that completes when the table lacks nothing.</returns>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes.</exception>
    /// <exception cref="InvalidOperationException">The table differs, and the message lists every
    /// difference; or the connection has a transaction, is not open, is read-only or lacks
    /// <c>TEMPORARY</c> on the database; or an ambient transaction is current.</exception>
    /// <exception cref="DbException">PostgreSQL refused a statement.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the comparison
    /// completed.</exception>
    public static Task VerifyDueIntentTableAsync(
        DbConnection connection,
        StorageTable table,
        CancellationToken cancellationToken = default
    ) =>
        StorageVerifications.VerifyAsync(
            [PostgresMessagingTables.DueIntent(table)],
            connection,
            cancellationToken
        );

    /// <summary>The DDL of one pair of contribution tables.</summary>
    /// <param name="sets">The set table.</param>
    /// <param name="contributions">The contribution table, which references the set table.</param>
    /// <returns>Two CREATE TABLE statements.</returns>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes, or both tables are
    /// the same.</exception>
    public static string CreateContributionTablesSql(StorageTable sets, StorageTable contributions)
    {
        var (quotedSets, quotedContributions) = PostgresSql.QuotePair(sets, contributions);
        return $"""
            CREATE TABLE {quotedSets} (
                scope_key character varying(256) COLLATE "C" NOT NULL,
                work_id uuid NOT NULL,
                generation_id uuid NOT NULL,
                expected jsonb NOT NULL,
                completion jsonb NOT NULL,
                due_at timestamp with time zone,
                timeout_signal jsonb,
                timeout_outcome jsonb,
                state integer NOT NULL,
                closed_at timestamp with time zone,
                PRIMARY KEY (scope_key, work_id, generation_id),
                CONSTRAINT ck_contribution_set_state CHECK (state IN (1, 2, 3)),
                CONSTRAINT ck_contribution_set_timeout CHECK ((due_at IS NULL) = (timeout_signal IS NULL) AND (due_at IS NULL) = (timeout_outcome IS NULL))
            );
            CREATE TABLE {quotedContributions} (
                scope_key character varying(256) COLLATE "C" NOT NULL,
                work_id uuid NOT NULL,
                generation_id uuid NOT NULL,
                contributor_id character varying(256) COLLATE "C" NOT NULL,
                name text NOT NULL,
                schema_version integer NOT NULL,
                payload jsonb NOT NULL,
                PRIMARY KEY (scope_key, work_id, generation_id, contributor_id),
                FOREIGN KEY (scope_key, work_id, generation_id) REFERENCES {quotedSets},
                CONSTRAINT ck_contribution_schema CHECK (schema_version > 0)
            );
            """;
    }

    /// <summary>Verifies that a live pair of contribution tables has everything the DDL of
    /// <see cref="CreateContributionTablesSql"/> gives it.</summary>
    /// <param name="connection">An open connection with no transaction on it, neither one begun
    /// through the driver nor one begun with SQL text.</param>
    /// <param name="sets">The live set table.</param>
    /// <param name="contributions">The live contribution table.</param>
    /// <param name="cancellationToken">Cancels the comparison.</param>
    /// <returns>A task that completes when neither table lacks anything.</returns>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes, or both tables are
    /// the same.</exception>
    /// <exception cref="InvalidOperationException">A table differs, and the message lists every
    /// difference; or the connection has a transaction, is not open, is read-only or lacks
    /// <c>TEMPORARY</c> on the database; or an ambient transaction is current.</exception>
    /// <exception cref="DbException">PostgreSQL refused a statement.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the comparison
    /// completed.</exception>
    public static Task VerifyContributionTablesAsync(
        DbConnection connection,
        StorageTable sets,
        StorageTable contributions,
        CancellationToken cancellationToken = default
    ) =>
        StorageVerifications.VerifyAsync(
            PostgresMessagingTables.ContributionPair(sets, contributions),
            connection,
            cancellationToken
        );

    /// <summary>The DDL of one table of recurring generations.</summary>
    /// <remarks>It needs PostgreSQL 16 or later, for the <c>IS JSON</c> predicate.</remarks>
    /// <param name="table">The generation table.</param>
    /// <returns>A CREATE TABLE statement.</returns>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes.</exception>
    public static string CreateRecurringIntentTableSql(StorageTable table) => $"""
        CREATE TABLE {PostgresSql.Quote(table)} (
            scope_key character varying(256) COLLATE "C" NOT NULL,
            schedule_id uuid NOT NULL,
            generation_id uuid NOT NULL,
            definition text NOT NULL,
            progress text NOT NULL,
            state integer NOT NULL,
            stopped_at timestamp with time zone,
            PRIMARY KEY (scope_key, schedule_id, generation_id),
            CONSTRAINT ck_recurrence_json CHECK (definition IS JSON AND progress IS JSON),
            CONSTRAINT ck_recurrence_state CHECK (state IN (1, 2, 3))
        );
        """;

    /// <summary>Verifies that a live recurring-generation table has everything the DDL of
    /// <see cref="CreateRecurringIntentTableSql"/> gives it.</summary>
    /// <param name="connection">An open connection with no transaction on it, neither one begun
    /// through the driver nor one begun with SQL text.</param>
    /// <param name="table">The live recurring-generation table.</param>
    /// <param name="cancellationToken">Cancels the comparison.</param>
    /// <returns>A task that completes when the table lacks nothing.</returns>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes.</exception>
    /// <exception cref="InvalidOperationException">The table differs, and the message lists every
    /// difference; or the connection has a transaction, is not open, is read-only or lacks
    /// <c>TEMPORARY</c> on the database; or an ambient transaction is current.</exception>
    /// <exception cref="DbException">PostgreSQL refused a statement.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the comparison
    /// completed.</exception>
    public static Task VerifyRecurringIntentTableAsync(
        DbConnection connection,
        StorageTable table,
        CancellationToken cancellationToken = default
    ) =>
        StorageVerifications.VerifyAsync(
            [PostgresMessagingTables.RecurringIntent(table)],
            connection,
            cancellationToken
        );

    /// <summary>The DDL of one workflow table.</summary>
    /// <param name="table">The workflow table.</param>
    /// <returns>A CREATE TABLE statement.</returns>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes.</exception>
    public static string CreateWorkflowTableSql(StorageTable table) => $"""
        CREATE TABLE {PostgresSql.Quote(table)} (
            workflow_type character varying(256) COLLATE "C" NOT NULL,
            id uuid NOT NULL,
            tenant_key character varying(256) COLLATE "C",
            definition_version integer NOT NULL,
            version bigint NOT NULL,
            status integer NOT NULL,
            continuation_name text,
            pending_command_id uuid,
            initial_input jsonb NOT NULL,
            state jsonb NOT NULL,
            operations jsonb NOT NULL,
            completed_at timestamp with time zone,
            PRIMARY KEY (workflow_type, id),
            CONSTRAINT ck_workflow_continuation CHECK ((status = 2 AND continuation_name IS NULL) OR (status IN (1, 3) AND continuation_name IS NOT NULL)),
            CONSTRAINT ck_workflow_pending_command CHECK ((status = 1 AND pending_command_id IS NOT NULL) OR (status <> 1 AND pending_command_id IS NULL)),
            CONSTRAINT ck_workflow_versions CHECK (definition_version > 0 AND version > 0)
        );
        """;

    /// <summary>Verifies that a live workflow table has everything the DDL of
    /// <see cref="CreateWorkflowTableSql"/> gives it.</summary>
    /// <param name="connection">An open connection with no transaction on it, neither one begun
    /// through the driver nor one begun with SQL text.</param>
    /// <param name="table">The live workflow table.</param>
    /// <param name="cancellationToken">Cancels the comparison.</param>
    /// <returns>A task that completes when the table lacks nothing.</returns>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes.</exception>
    /// <exception cref="InvalidOperationException">The table differs, and the message lists every
    /// difference; or the connection has a transaction, is not open, is read-only or lacks
    /// <c>TEMPORARY</c> on the database; or an ambient transaction is current.</exception>
    /// <exception cref="DbException">PostgreSQL refused a statement.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the comparison
    /// completed.</exception>
    public static Task VerifyWorkflowTableAsync(
        DbConnection connection,
        StorageTable table,
        CancellationToken cancellationToken = default
    ) =>
        StorageVerifications.VerifyAsync(
            [PostgresMessagingTables.Workflow(table)],
            connection,
            cancellationToken
        );
}
