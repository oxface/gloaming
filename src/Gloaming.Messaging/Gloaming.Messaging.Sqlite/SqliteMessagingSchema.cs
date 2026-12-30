using System.Data.Common;
using Gloaming.StorageVerification.StorageAuthoring;

namespace Gloaming.Messaging.Sqlite;

/// <summary>The SQLite DDL of the provided tables, as text, and the verification of live tables against
/// it.</summary>
/// <remarks>
/// Copy the text into a migration or script you own, such as <c>migrationBuilder.Sql(...)</c> in an EF
/// migration or a DbUp script; nothing here runs it. A table's schema is a database name on the
/// connection: <c>main</c>, <c>temp</c> or an attached database. The statements create a
/// <c>STRICT</c> table with GUIDs as lowercase text, times as integer Unix milliseconds from the host
/// clock, the caller's due instants as integer Unix microseconds, JSON payloads as text checked with
/// <c>json_valid</c>, check constraints, and the indexes the operations rely on: pending claims and
/// releases, dead-letter reads and retention. The <c>_id_format</c> checks refuse a GUID in any
/// other form, such as upper case, because the operations find a row by its text. The indexes are
/// named after the table with the suffixes <c>_pending</c>, <c>_dead_letters</c> and
/// <c>_dispatched</c> (outbox), <c>_processed</c> (inbox) or <c>_closed</c> (due intents). Journal
/// mode, such as WAL, stays the consumer's.
/// <para>
/// Each <c>Verify…</c> method compares a live table with a temporary one that it creates from the
/// same text, in a transaction that it always rolls back and that takes no write lock on the live
/// table's database. Nothing calls it for you. It looks from the text to the live table: it reports
/// what the text has and the table lacks or has differently, and of what the table has in addition
/// only a column that is <c>NOT NULL</c> without a default. It accepts a <c>tenant_key</c> tightened
/// to <c>NOT NULL</c> and compares no constraint or index name. It sees no triggers or rows.
/// </para>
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
                route_key TEXT NOT NULL,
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
                CONSTRAINT ck_outbox_id_format CHECK (message_id GLOB {SqliteSql.IdPattern}),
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
            )} ON {name} (available_at, queued_at) WHERE dispatched_at IS NULL AND dead_lettered_at IS NULL;
            CREATE INDEX {SqliteSql.Index(
                table,
                "dead_letters"
            )} ON {name} (route_key, dead_lettered_at, message_id) WHERE dispatched_at IS NULL AND dead_lettered_at IS NOT NULL;
            CREATE INDEX {SqliteSql.Index(
                table,
                "dispatched"
            )} ON {name} (route_key, dispatched_at, message_id) WHERE dispatched_at IS NOT NULL;
            """;
    }

    /// <summary>Verifies that a live outbox table has everything the DDL of
    /// <see cref="CreateOutboxTableSql"/> gives it.</summary>
    /// <param name="connection">An open connection with no transaction on it, neither one begun
    /// through the driver nor one begun with SQL text.</param>
    /// <param name="table">The live outbox table.</param>
    /// <param name="cancellationToken">Cancels the comparison.</param>
    /// <returns>A task that completes when the table lacks nothing.</returns>
    /// <exception cref="InvalidOperationException">The table differs, and the message lists every
    /// difference; or the connection has a transaction or is not open; or an ambient transaction is
    /// current.</exception>
    /// <exception cref="DbException">SQLite refused a statement, for example because
    /// <c>PRAGMA query_only</c> is on.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the comparison
    /// completed.</exception>
    public static Task VerifyOutboxTableAsync(
        DbConnection connection,
        StorageTable table,
        CancellationToken cancellationToken = default
    ) =>
        StorageVerifications.VerifyAsync(
            [SqliteMessagingTables.Outbox(table)],
            connection,
            cancellationToken
        );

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
                CONSTRAINT ck_inbox_id_format CHECK (message_id GLOB {SqliteSql.IdPattern} AND receipt_id GLOB {SqliteSql.IdPattern}),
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

    /// <summary>Verifies that a live inbox table has everything the DDL of
    /// <see cref="CreateInboxTableSql"/> gives it.</summary>
    /// <param name="connection">An open connection with no transaction on it, neither one begun
    /// through the driver nor one begun with SQL text.</param>
    /// <param name="table">The live inbox table.</param>
    /// <param name="cancellationToken">Cancels the comparison.</param>
    /// <returns>A task that completes when the table lacks nothing.</returns>
    /// <exception cref="InvalidOperationException">The table differs, and the message lists every
    /// difference; or the connection has a transaction or is not open; or an ambient transaction is
    /// current.</exception>
    /// <exception cref="DbException">SQLite refused a statement, for example because
    /// <c>PRAGMA query_only</c> is on.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the comparison
    /// completed.</exception>
    public static Task VerifyInboxTableAsync(
        DbConnection connection,
        StorageTable table,
        CancellationToken cancellationToken = default
    ) =>
        StorageVerifications.VerifyAsync(
            [SqliteMessagingTables.Inbox(table)],
            connection,
            cancellationToken
        );

    /// <summary>The DDL of one due-intent table.</summary>
    /// <param name="table">The due-intent table.</param>
    /// <returns>A CREATE TABLE statement followed by two CREATE INDEX statements.</returns>
    public static string CreateDueIntentTableSql(StorageTable table)
    {
        string quoted = SqliteSql.Quote(table);
        string name = SqliteSql.Identifier(table.Name);
        return $"""
            CREATE TABLE {quoted} (
                scope_key TEXT NOT NULL,
                schedule_id TEXT NOT NULL,
                occurrence_id TEXT NOT NULL,
                due_at INTEGER NOT NULL,
                state INTEGER NOT NULL,
                closed_at INTEGER,
                message_id TEXT NOT NULL UNIQUE,
                route_key TEXT NOT NULL,
                message_name TEXT NOT NULL,
                schema_version INTEGER NOT NULL,
                payload TEXT NOT NULL,
                tenant_key TEXT,
                correlation_id TEXT,
                causation_id TEXT,
                trace_parent TEXT,
                trace_state TEXT,
                PRIMARY KEY (scope_key, schedule_id, occurrence_id),
                CONSTRAINT ck_due_intent_closed CHECK ((state = 1) = (closed_at IS NULL)),
                CONSTRAINT ck_due_intent_id_format CHECK (schedule_id GLOB {SqliteSql.IdPattern} AND occurrence_id GLOB {SqliteSql.IdPattern} AND message_id GLOB {SqliteSql.IdPattern}),
                CONSTRAINT ck_due_intent_payload CHECK (json_valid(payload)),
                CONSTRAINT ck_due_intent_schema CHECK (schema_version > 0),
                CONSTRAINT ck_due_intent_state CHECK (state IN (1, 2, 3))
            ) STRICT;
            CREATE INDEX {SqliteSql.Index(
                table,
                "pending"
            )} ON {name} (scope_key, due_at, schedule_id, occurrence_id) WHERE state = 1;
            CREATE INDEX {SqliteSql.Index(
                table,
                "closed"
            )} ON {name} (scope_key, closed_at, schedule_id, occurrence_id) WHERE closed_at IS NOT NULL;
            """;
    }

    /// <summary>Verifies that a live due-intent table has everything the DDL of
    /// <see cref="CreateDueIntentTableSql"/> gives it.</summary>
    /// <param name="connection">An open connection with no transaction on it, neither one begun
    /// through the driver nor one begun with SQL text.</param>
    /// <param name="table">The live due-intent table.</param>
    /// <param name="cancellationToken">Cancels the comparison.</param>
    /// <returns>A task that completes when the table lacks nothing.</returns>
    /// <exception cref="InvalidOperationException">The table differs, and the message lists every
    /// difference; or the connection has a transaction or is not open; or an ambient transaction is
    /// current.</exception>
    /// <exception cref="DbException">SQLite refused a statement, for example because
    /// <c>PRAGMA query_only</c> is on.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the comparison
    /// completed.</exception>
    public static Task VerifyDueIntentTableAsync(
        DbConnection connection,
        StorageTable table,
        CancellationToken cancellationToken = default
    ) =>
        StorageVerifications.VerifyAsync(
            [SqliteMessagingTables.DueIntent(table)],
            connection,
            cancellationToken
        );

    /// <summary>The DDL of one pair of contribution tables.</summary>
    /// <param name="sets">The set table.</param>
    /// <param name="contributions">The contribution table, which references the set table and has the
    /// same schema.</param>
    /// <returns>Two CREATE TABLE statements.</returns>
    /// <exception cref="ArgumentException">Both tables are the same, or their schemas
    /// differ.</exception>
    public static string CreateContributionTablesSql(StorageTable sets, StorageTable contributions)
    {
        var (quotedSets, quotedContributions) = SqliteSql.QuotePair(sets, contributions);
        return $"""
            CREATE TABLE {quotedSets} (
                scope_key TEXT NOT NULL,
                work_id TEXT NOT NULL,
                generation_id TEXT NOT NULL,
                expected TEXT NOT NULL,
                completion TEXT NOT NULL,
                due_at INTEGER,
                timeout_signal TEXT,
                timeout_outcome TEXT,
                state INTEGER NOT NULL,
                closed_at INTEGER,
                PRIMARY KEY (scope_key, work_id, generation_id),
                CONSTRAINT ck_contribution_set_id_format CHECK (work_id GLOB {SqliteSql.IdPattern} AND generation_id GLOB {SqliteSql.IdPattern}),
                CONSTRAINT ck_contribution_set_json CHECK (json_valid(expected) AND json_valid(completion) AND (timeout_signal IS NULL OR json_valid(timeout_signal)) AND (timeout_outcome IS NULL OR json_valid(timeout_outcome))),
                CONSTRAINT ck_contribution_set_state CHECK (state IN (1, 2, 3)),
                CONSTRAINT ck_contribution_set_timeout CHECK ((due_at IS NULL) = (timeout_signal IS NULL) AND (due_at IS NULL) = (timeout_outcome IS NULL))
            ) STRICT;
            CREATE TABLE {quotedContributions} (
                scope_key TEXT NOT NULL,
                work_id TEXT NOT NULL,
                generation_id TEXT NOT NULL,
                contributor_id TEXT NOT NULL,
                name TEXT NOT NULL,
                schema_version INTEGER NOT NULL,
                payload TEXT NOT NULL,
                PRIMARY KEY (scope_key, work_id, generation_id, contributor_id),
                FOREIGN KEY (scope_key, work_id, generation_id) REFERENCES {SqliteSql.Identifier(
                sets.Name
            )},
                CONSTRAINT ck_contribution_id_format CHECK (work_id GLOB {SqliteSql.IdPattern} AND generation_id GLOB {SqliteSql.IdPattern}),
                CONSTRAINT ck_contribution_payload CHECK (json_valid(payload)),
                CONSTRAINT ck_contribution_schema CHECK (schema_version > 0)
            ) STRICT;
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
    /// <exception cref="ArgumentException">Both tables are the same, or their schemas
    /// differ.</exception>
    /// <exception cref="InvalidOperationException">A table differs, and the message lists every
    /// difference; or the connection has a transaction or is not open; or an ambient transaction is
    /// current.</exception>
    /// <exception cref="DbException">SQLite refused a statement, for example because
    /// <c>PRAGMA query_only</c> is on.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the comparison
    /// completed.</exception>
    public static Task VerifyContributionTablesAsync(
        DbConnection connection,
        StorageTable sets,
        StorageTable contributions,
        CancellationToken cancellationToken = default
    ) =>
        StorageVerifications.VerifyAsync(
            SqliteMessagingTables.ContributionPair(sets, contributions),
            connection,
            cancellationToken
        );

    /// <summary>The DDL of one table of recurring generations.</summary>
    /// <param name="table">The generation table.</param>
    /// <returns>A CREATE TABLE statement.</returns>
    public static string CreateRecurringIntentTableSql(StorageTable table) => $"""
        CREATE TABLE {SqliteSql.Quote(table)} (
            scope_key TEXT NOT NULL,
            schedule_id TEXT NOT NULL,
            generation_id TEXT NOT NULL,
            definition TEXT NOT NULL,
            progress TEXT NOT NULL,
            state INTEGER NOT NULL,
            stopped_at INTEGER,
            PRIMARY KEY (scope_key, schedule_id, generation_id),
            CONSTRAINT ck_recurrence_id_format CHECK (schedule_id GLOB {SqliteSql.IdPattern} AND generation_id GLOB {SqliteSql.IdPattern}),
            CONSTRAINT ck_recurrence_json CHECK (json_valid(definition) AND json_valid(progress)),
            CONSTRAINT ck_recurrence_state CHECK (state IN (1, 2, 3))
        ) STRICT;
        """;

    /// <summary>Verifies that a live recurring-generation table has everything the DDL of
    /// <see cref="CreateRecurringIntentTableSql"/> gives it.</summary>
    /// <param name="connection">An open connection with no transaction on it, neither one begun
    /// through the driver nor one begun with SQL text.</param>
    /// <param name="table">The live recurring-generation table.</param>
    /// <param name="cancellationToken">Cancels the comparison.</param>
    /// <returns>A task that completes when the table lacks nothing.</returns>
    /// <exception cref="InvalidOperationException">The table differs, and the message lists every
    /// difference; or the connection has a transaction or is not open; or an ambient transaction is
    /// current.</exception>
    /// <exception cref="DbException">SQLite refused a statement, for example because
    /// <c>PRAGMA query_only</c> is on.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the comparison
    /// completed.</exception>
    public static Task VerifyRecurringIntentTableAsync(
        DbConnection connection,
        StorageTable table,
        CancellationToken cancellationToken = default
    ) =>
        StorageVerifications.VerifyAsync(
            [SqliteMessagingTables.RecurringIntent(table)],
            connection,
            cancellationToken
        );

    /// <summary>The DDL of one workflow table.</summary>
    /// <param name="table">The workflow table.</param>
    /// <returns>A CREATE TABLE statement.</returns>
    public static string CreateWorkflowTableSql(StorageTable table) => $"""
        CREATE TABLE {SqliteSql.Quote(table)} (
            workflow_type TEXT NOT NULL,
            id TEXT NOT NULL,
            tenant_key TEXT,
            definition_version INTEGER NOT NULL,
            version INTEGER NOT NULL,
            status INTEGER NOT NULL,
            continuation_name TEXT,
            pending_command_id TEXT,
            initial_input TEXT NOT NULL,
            state TEXT NOT NULL,
            operations TEXT NOT NULL,
            completed_at INTEGER,
            PRIMARY KEY (workflow_type, id),
            CONSTRAINT ck_workflow_continuation CHECK ((status = 2 AND continuation_name IS NULL) OR (status IN (1, 3) AND continuation_name IS NOT NULL)),
            CONSTRAINT ck_workflow_id_format CHECK (id GLOB {SqliteSql.IdPattern} AND pending_command_id GLOB {SqliteSql.IdPattern}),
            CONSTRAINT ck_workflow_json CHECK (json_valid(initial_input) AND json_valid(state) AND json_valid(operations)),
            CONSTRAINT ck_workflow_pending_command CHECK ((status = 1 AND pending_command_id IS NOT NULL) OR (status <> 1 AND pending_command_id IS NULL)),
            CONSTRAINT ck_workflow_versions CHECK (definition_version > 0 AND version > 0)
        ) STRICT;
        """;

    /// <summary>Verifies that a live workflow table has everything the DDL of
    /// <see cref="CreateWorkflowTableSql"/> gives it.</summary>
    /// <param name="connection">An open connection with no transaction on it, neither one begun
    /// through the driver nor one begun with SQL text.</param>
    /// <param name="table">The live workflow table.</param>
    /// <param name="cancellationToken">Cancels the comparison.</param>
    /// <returns>A task that completes when the table lacks nothing.</returns>
    /// <exception cref="InvalidOperationException">The table differs, and the message lists every
    /// difference; or the connection has a transaction or is not open; or an ambient transaction is
    /// current.</exception>
    /// <exception cref="DbException">SQLite refused a statement, for example because
    /// <c>PRAGMA query_only</c> is on.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the comparison
    /// completed.</exception>
    public static Task VerifyWorkflowTableAsync(
        DbConnection connection,
        StorageTable table,
        CancellationToken cancellationToken = default
    ) =>
        StorageVerifications.VerifyAsync(
            [SqliteMessagingTables.Workflow(table)],
            connection,
            cancellationToken
        );
}
