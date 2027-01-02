using System.Data.Common;
using Gloaming.StorageVerification.StorageAuthoring;

namespace Gloaming.Messaging.SqlServer;

/// <summary>The SQL Server DDL of the provided tables, as text, and the verification of live tables
/// against it.</summary>
/// <remarks>
/// Copy the text into a migration or script you own, such as <c>migrationBuilder.Sql(...)</c> in an EF
/// migration or a DbUp script; nothing here runs it. The schema must already exist. The statements
/// create the table with its database-clock defaults and check constraints and the filtered indexes
/// the operations rely on: pending claims in claim order, dead-letter reads and retention. Key columns
/// hold the 256 characters that <see cref="MessagingStorageRules.AdmitKey"/> admits and compare under
/// a binary collation. The inbox primary key is nonclustered, so its index entry holds two such keys,
/// and the inbox is clustered on its arrival time and receipt, which locate one delivery. The
/// contributions' primary key is nonclustered too, and that table is clustered on the set. Every key,
/// foreign key, check and default has a name that holds the table's, as in <c>ck_outbox_lease</c>, and
/// the indexes have names that are unique per table, so several tables can share a schema. Grants stay
/// the consumer's.
/// <para>
/// Each <c>Verify…</c> method compares a live table with a temporary one that it creates from the
/// same text, in a transaction that it always rolls back. Nothing calls it for you. It looks from the
/// text to the live table: it reports what the text has and the table lacks or has differently, and
/// of what the table has in addition only a column that is <c>NOT NULL</c> without a default. It
/// accepts a <c>tenant_key</c> tightened to <c>NOT NULL</c> and compares no constraint or index name,
/// except those that a statement names: the inbox's <c>ix_pending</c> and <c>ix_processed</c>, and
/// the due intents' <c>ix_pending</c> and <c>ix_closed</c>. It sees no grants, triggers or rows. It
/// needs <c>VIEW DEFINITION</c> on the table: without it, SQL Server hides the text of checks,
/// defaults and index filters.
/// </para>
/// </remarks>
public static class SqlServerMessagingSchema
{
    /// <summary>The DDL of one outbox table.</summary>
    /// <param name="table">The outbox table.</param>
    /// <returns>A CREATE TABLE statement followed by three CREATE INDEX statements.</returns>
    /// <exception cref="ArgumentException">A name is longer than 128 UTF-16 code units.</exception>
    public static string CreateOutboxTableSql(StorageTable table)
    {
        string quoted = SqlServerSql.Quote(table);
        return $"""
            CREATE TABLE {quoted} (
                message_id uniqueidentifier NOT NULL,
                route_key nvarchar(256) COLLATE {SqlServerSql.KeyCollation} NOT NULL,
                message_name nvarchar(max) NOT NULL,
                schema_version int NOT NULL,
                payload nvarchar(max) NOT NULL,
                tenant_key nvarchar(max) NULL,
                correlation_id nvarchar(max) NULL,
                causation_id nvarchar(max) NULL,
                trace_parent nvarchar(max) NULL,
                trace_state nvarchar(max) NULL,
                queued_at datetimeoffset(7) NOT NULL {Default(
                table,
                "queued_at"
            )}DEFAULT {SqlServerSql.Clock},
                available_at datetimeoffset(7) NOT NULL {Default(
                table,
                "available_at"
            )}DEFAULT {SqlServerSql.Clock},
                dispatched_at datetimeoffset(7) NULL,
                lease_token uniqueidentifier NULL,
                lease_until datetimeoffset(7) NULL,
                attempts bigint NOT NULL,
                revision bigint NOT NULL {Default(table, "revision")}DEFAULT 0,
                failure_count bigint NOT NULL {Default(table, "failure_count")}DEFAULT 0,
                failures_since_redrive bigint NOT NULL {Default(
                table,
                "failures_since_redrive"
            )}DEFAULT 0,
                last_failed_at datetimeoffset(7) NULL,
                last_failure_code nvarchar(128) COLLATE {SqlServerSql.KeyCollation} NULL,
                dead_lettered_at datetimeoffset(7) NULL,
                redrive_count bigint NOT NULL {Default(table, "redrive_count")}DEFAULT 0,
                last_redriven_at datetimeoffset(7) NULL,
                {Key(table)}PRIMARY KEY (message_id),
                {Check(table, "attempts")}CHECK (attempts >= 0),
                {Check(table, "payload")}CHECK (ISJSON(payload, VALUE) = 1),
                {Check(table, "schema")}CHECK (schema_version > 0),
                {Check(
                table,
                "failure_metadata"
            )}CHECK ((failure_count = 0 AND last_failed_at IS NULL AND last_failure_code IS NULL AND dead_lettered_at IS NULL) OR (failure_count > 0 AND last_failed_at IS NOT NULL AND last_failure_code IS NOT NULL AND LEN(last_failure_code) > 0)),
                {Check(
                table,
                "lease"
            )}CHECK ((lease_token IS NULL AND lease_until IS NULL) OR (lease_token IS NOT NULL AND lease_until IS NOT NULL)),
                {Check(
                table,
                "recovery_counts"
            )}CHECK (revision >= 0 AND failure_count >= 0 AND failures_since_redrive >= 0 AND failures_since_redrive <= failure_count AND failure_count <= attempts AND redrive_count >= 0),
                {Check(
                table,
                "recovery_state"
            )}CHECK ((dispatched_at IS NULL OR dead_lettered_at IS NULL) AND ((dispatched_at IS NULL AND dead_lettered_at IS NULL) OR lease_token IS NULL)),
                {Check(
                table,
                "redrive_metadata"
            )}CHECK ((redrive_count = 0 AND last_redriven_at IS NULL) OR (redrive_count > 0 AND last_redriven_at IS NOT NULL))
            );
            CREATE INDEX [ix_pending] ON {quoted} (available_at, queued_at, message_id) INCLUDE (lease_until, route_key, dispatched_at, dead_lettered_at) WHERE dispatched_at IS NULL AND dead_lettered_at IS NULL;
            CREATE INDEX [ix_dead_letters] ON {quoted} (route_key, dead_lettered_at, message_id) INCLUDE (dispatched_at) WHERE dispatched_at IS NULL AND dead_lettered_at IS NOT NULL;
            CREATE INDEX [ix_dispatched] ON {quoted} (route_key, dispatched_at, message_id) WHERE dispatched_at IS NOT NULL;
            """;
    }

    /// <summary>Verifies that a live outbox table has everything the DDL of
    /// <see cref="CreateOutboxTableSql"/> gives it.</summary>
    /// <param name="connection">An open connection with no transaction on it, neither one begun
    /// through the driver nor one begun with SQL text.</param>
    /// <param name="table">The live outbox table.</param>
    /// <param name="cancellationToken">Cancels the comparison.</param>
    /// <returns>A task that completes when the table lacks nothing.</returns>
    /// <exception cref="ArgumentException">A name is longer than 128 UTF-16 code units.</exception>
    /// <exception cref="InvalidOperationException">The table differs, and the message lists every
    /// difference; or the connection has a transaction or is not open; or an ambient transaction is
    /// current; or the login lacks <c>VIEW DEFINITION</c> on the table; or the database has a
    /// compatibility level below 110.</exception>
    /// <exception cref="DbException">SQL Server refused a statement.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the comparison
    /// completed.</exception>
    public static Task VerifyOutboxTableAsync(
        DbConnection connection,
        StorageTable table,
        CancellationToken cancellationToken = default
    ) =>
        StorageVerifications.VerifyAsync(
            [SqlServerMessagingTables.Outbox(table)],
            connection,
            cancellationToken
        );

    /// <summary>The DDL of one inbox table.</summary>
    /// <param name="table">The inbox table.</param>
    /// <returns>A CREATE TABLE statement with a nonclustered primary key, a unique clustered index on
    /// the arrival time and receipt, and three CREATE INDEX statements.</returns>
    /// <exception cref="ArgumentException">A name is longer than 128 UTF-16 code units.</exception>
    public static string CreateInboxTableSql(StorageTable table)
    {
        string quoted = SqlServerSql.Quote(table);
        return $"""
            CREATE TABLE {quoted} (
                subscription_key nvarchar(256) COLLATE {SqlServerSql.KeyCollation} NOT NULL,
                producer_key nvarchar(256) COLLATE {SqlServerSql.KeyCollation} NOT NULL,
                message_id uniqueidentifier NOT NULL,
                receipt_id uniqueidentifier NOT NULL {Default(table, "receipt_id")}DEFAULT NEWID(),
                message_name nvarchar(max) NOT NULL,
                schema_version int NOT NULL,
                payload nvarchar(max) NOT NULL,
                tenant_key nvarchar(max) NULL,
                correlation_id nvarchar(max) NULL,
                causation_id nvarchar(max) NULL,
                trace_parent nvarchar(max) NULL,
                trace_state nvarchar(max) NULL,
                received_at datetimeoffset(7) NOT NULL {Default(
                table,
                "received_at"
            )}DEFAULT {SqlServerSql.Clock},
                available_at datetimeoffset(7) NOT NULL {Default(
                table,
                "available_at"
            )}DEFAULT {SqlServerSql.Clock},
                processed_at datetimeoffset(7) NULL,
                revision bigint NOT NULL {Default(table, "revision")}DEFAULT 0,
                failure_count bigint NOT NULL {Default(table, "failure_count")}DEFAULT 0,
                failures_since_redrive bigint NOT NULL {Default(
                table,
                "failures_since_redrive"
            )}DEFAULT 0,
                last_failed_at datetimeoffset(7) NULL,
                last_failure_code nvarchar(128) COLLATE {SqlServerSql.KeyCollation} NULL,
                dead_lettered_at datetimeoffset(7) NULL,
                redrive_count bigint NOT NULL {Default(table, "redrive_count")}DEFAULT 0,
                last_redriven_at datetimeoffset(7) NULL,
                {Key(table)}PRIMARY KEY NONCLUSTERED (subscription_key, producer_key, message_id),
                {Check(
                table,
                "receipt"
            )}CHECK (receipt_id <> '00000000-0000-0000-0000-000000000000'),
                {Check(table, "payload")}CHECK (ISJSON(payload, VALUE) = 1),
                {Check(table, "schema")}CHECK (schema_version > 0),
                {Check(
                table,
                "failure_metadata"
            )}CHECK ((failure_count = 0 AND last_failed_at IS NULL AND last_failure_code IS NULL AND dead_lettered_at IS NULL) OR (failure_count > 0 AND last_failed_at IS NOT NULL AND last_failure_code IS NOT NULL AND LEN(last_failure_code) > 0)),
                {Check(
                table,
                "recovery_counts"
            )}CHECK (revision >= 0 AND failure_count >= 0 AND failures_since_redrive >= 0 AND failures_since_redrive <= failure_count AND redrive_count >= 0),
                {Check(
                table,
                "recovery_state"
            )}CHECK (processed_at IS NULL OR dead_lettered_at IS NULL),
                {Check(
                table,
                "redrive_metadata"
            )}CHECK ((redrive_count = 0 AND last_redriven_at IS NULL) OR (redrive_count > 0 AND last_redriven_at IS NOT NULL))
            );
            CREATE UNIQUE CLUSTERED INDEX [ix_received] ON {quoted} (received_at, receipt_id);
            CREATE INDEX [ix_pending] ON {quoted} (subscription_key, available_at, received_at, producer_key, message_id) INCLUDE (processed_at, dead_lettered_at) WHERE processed_at IS NULL AND dead_lettered_at IS NULL;
            CREATE INDEX [ix_dead_letters] ON {quoted} (subscription_key, producer_key, dead_lettered_at, message_id) INCLUDE (processed_at) WHERE processed_at IS NULL AND dead_lettered_at IS NOT NULL;
            CREATE INDEX [ix_processed] ON {quoted} (subscription_key, producer_key, processed_at, message_id) WHERE processed_at IS NOT NULL AND dead_lettered_at IS NULL;
            """;
    }

    /// <summary>Verifies that a live inbox table has everything the DDL of
    /// <see cref="CreateInboxTableSql"/> gives it.</summary>
    /// <param name="connection">An open connection with no transaction on it, neither one begun
    /// through the driver nor one begun with SQL text.</param>
    /// <param name="table">The live inbox table.</param>
    /// <param name="cancellationToken">Cancels the comparison.</param>
    /// <returns>A task that completes when the table lacks nothing.</returns>
    /// <exception cref="ArgumentException">A name is longer than 128 UTF-16 code units.</exception>
    /// <exception cref="InvalidOperationException">The table differs, and the message lists every
    /// difference; or the connection has a transaction or is not open; or an ambient transaction is
    /// current; or the login lacks <c>VIEW DEFINITION</c> on the table; or the database has a
    /// compatibility level below 110.</exception>
    /// <exception cref="DbException">SQL Server refused a statement.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the comparison
    /// completed.</exception>
    public static Task VerifyInboxTableAsync(
        DbConnection connection,
        StorageTable table,
        CancellationToken cancellationToken = default
    ) =>
        StorageVerifications.VerifyAsync(
            [SqlServerMessagingTables.Inbox(table)],
            connection,
            cancellationToken
        );

    /// <summary>The DDL of one due-intent table.</summary>
    /// <param name="table">The due-intent table.</param>
    /// <returns>A CREATE TABLE statement followed by three CREATE INDEX statements.</returns>
    /// <exception cref="ArgumentException">A name is longer than 128 UTF-16 code units.</exception>
    public static string CreateDueIntentTableSql(StorageTable table)
    {
        string quoted = SqlServerSql.Quote(table);
        return $"""
            CREATE TABLE {quoted} (
                scope_key nvarchar(256) COLLATE {SqlServerSql.KeyCollation} NOT NULL,
                schedule_id uniqueidentifier NOT NULL,
                occurrence_id uniqueidentifier NOT NULL,
                due_at datetimeoffset(7) NOT NULL,
                state int NOT NULL,
                closed_at datetimeoffset(7) NULL,
                message_id uniqueidentifier NOT NULL,
                route_key nvarchar(256) COLLATE {SqlServerSql.KeyCollation} NOT NULL,
                message_name nvarchar(max) NOT NULL,
                schema_version int NOT NULL,
                payload nvarchar(max) NOT NULL,
                tenant_key nvarchar(max) NULL,
                correlation_id nvarchar(max) NULL,
                causation_id nvarchar(max) NULL,
                trace_parent nvarchar(max) NULL,
                trace_state nvarchar(max) NULL,
                {Key(table)}PRIMARY KEY (scope_key, schedule_id, occurrence_id),
                {Check(
                table,
                "closed"
            )}CHECK ((state = 1 AND closed_at IS NULL) OR (state <> 1 AND closed_at IS NOT NULL)),
                {Check(table, "payload")}CHECK (ISJSON(payload, VALUE) = 1),
                {Check(table, "schema")}CHECK (schema_version > 0),
                {Check(table, "state")}CHECK (state IN (1, 2, 3))
            );
            CREATE UNIQUE INDEX [ix_message] ON {quoted} (message_id);
            CREATE INDEX [ix_pending] ON {quoted} (scope_key, due_at, schedule_id, occurrence_id) WHERE state = 1;
            CREATE INDEX [ix_closed] ON {quoted} (scope_key, closed_at, schedule_id, occurrence_id) WHERE closed_at IS NOT NULL;
            """;
    }

    /// <summary>Verifies that a live due-intent table has everything the DDL of
    /// <see cref="CreateDueIntentTableSql"/> gives it.</summary>
    /// <param name="connection">An open connection with no transaction on it, neither one begun
    /// through the driver nor one begun with SQL text.</param>
    /// <param name="table">The live due-intent table.</param>
    /// <param name="cancellationToken">Cancels the comparison.</param>
    /// <returns>A task that completes when the table lacks nothing.</returns>
    /// <exception cref="ArgumentException">A name is longer than 128 UTF-16 code units.</exception>
    /// <exception cref="InvalidOperationException">The table differs, and the message lists every
    /// difference; or the connection has a transaction or is not open; or an ambient transaction is
    /// current; or the login lacks <c>VIEW DEFINITION</c> on the table; or the database has a
    /// compatibility level below 110.</exception>
    /// <exception cref="DbException">SQL Server refused a statement.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the comparison
    /// completed.</exception>
    public static Task VerifyDueIntentTableAsync(
        DbConnection connection,
        StorageTable table,
        CancellationToken cancellationToken = default
    ) =>
        StorageVerifications.VerifyAsync(
            [SqlServerMessagingTables.DueIntent(table)],
            connection,
            cancellationToken
        );

    /// <summary>The DDL of one pair of contribution tables.</summary>
    /// <param name="sets">The set table.</param>
    /// <param name="contributions">The contribution table, which references the set table.</param>
    /// <returns>Two CREATE TABLE statements, the second with a nonclustered primary key, and a CREATE
    /// CLUSTERED INDEX statement on the set of each contribution.</returns>
    /// <exception cref="ArgumentException">A name is longer than 128 UTF-16 code units, or both tables
    /// are the same.</exception>
    public static string CreateContributionTablesSql(StorageTable sets, StorageTable contributions)
    {
        var (quotedSets, quotedContributions) = SqlServerSql.QuotePair(sets, contributions);
        return $"""
            CREATE TABLE {quotedSets} (
                scope_key nvarchar(256) COLLATE {SqlServerSql.KeyCollation} NOT NULL,
                work_id uniqueidentifier NOT NULL,
                generation_id uniqueidentifier NOT NULL,
                expected nvarchar(max) NOT NULL,
                completion nvarchar(max) NOT NULL,
                due_at datetimeoffset(7) NULL,
                timeout_signal nvarchar(max) NULL,
                timeout_outcome nvarchar(max) NULL,
                state int NOT NULL,
                closed_at datetimeoffset(7) NULL,
                {Key(sets)}PRIMARY KEY (scope_key, work_id, generation_id),
                {Check(
                sets,
                "json"
            )}CHECK (ISJSON(expected, VALUE) = 1 AND ISJSON(completion, VALUE) = 1 AND (timeout_signal IS NULL OR ISJSON(timeout_signal, VALUE) = 1) AND (timeout_outcome IS NULL OR ISJSON(timeout_outcome, VALUE) = 1)),
                {Check(sets, "state")}CHECK (state IN (1, 2, 3)),
                {Check(
                sets,
                "timeout"
            )}CHECK ((due_at IS NULL AND timeout_signal IS NULL AND timeout_outcome IS NULL) OR (due_at IS NOT NULL AND timeout_signal IS NOT NULL AND timeout_outcome IS NOT NULL))
            );
            CREATE TABLE {quotedContributions} (
                scope_key nvarchar(256) COLLATE {SqlServerSql.KeyCollation} NOT NULL,
                work_id uniqueidentifier NOT NULL,
                generation_id uniqueidentifier NOT NULL,
                contributor_id nvarchar(256) COLLATE {SqlServerSql.KeyCollation} NOT NULL,
                name nvarchar(max) NOT NULL,
                schema_version int NOT NULL,
                payload nvarchar(max) NOT NULL,
                {Key(contributions)}PRIMARY KEY NONCLUSTERED (scope_key, work_id, generation_id, contributor_id),
                {SqlServerSql.Constraint(
                "fk_",
                contributions,
                "_set"
            )}FOREIGN KEY (scope_key, work_id, generation_id) REFERENCES {quotedSets} (scope_key, work_id, generation_id),
                {Check(contributions, "payload")}CHECK (ISJSON(payload, VALUE) = 1),
                {Check(contributions, "schema")}CHECK (schema_version > 0)
            );
            CREATE CLUSTERED INDEX [ix_set] ON {quotedContributions} (scope_key, work_id, generation_id);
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
    /// <exception cref="ArgumentException">A name is longer than 128 UTF-16 code units, or both tables
    /// are the same.</exception>
    /// <exception cref="InvalidOperationException">A table differs, and the message lists every
    /// difference; or the connection has a transaction or is not open; or an ambient transaction is
    /// current; or the login lacks <c>VIEW DEFINITION</c> on a table; or the database has a
    /// compatibility level below 110.</exception>
    /// <exception cref="DbException">SQL Server refused a statement.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the comparison
    /// completed.</exception>
    public static Task VerifyContributionTablesAsync(
        DbConnection connection,
        StorageTable sets,
        StorageTable contributions,
        CancellationToken cancellationToken = default
    ) =>
        StorageVerifications.VerifyAsync(
            SqlServerMessagingTables.ContributionPair(sets, contributions),
            connection,
            cancellationToken
        );

    /// <summary>The DDL of one table of recurring generations.</summary>
    /// <param name="table">The generation table.</param>
    /// <returns>A CREATE TABLE statement.</returns>
    /// <exception cref="ArgumentException">A name is longer than 128 UTF-16 code units.</exception>
    public static string CreateRecurringIntentTableSql(StorageTable table) =>
        $"""
        CREATE TABLE {SqlServerSql.Quote(table)} (
            scope_key nvarchar(256) COLLATE {SqlServerSql.KeyCollation} NOT NULL,
            schedule_id uniqueidentifier NOT NULL,
            generation_id uniqueidentifier NOT NULL,
            definition nvarchar(max) NOT NULL,
            progress nvarchar(max) NOT NULL,
            state int NOT NULL,
            stopped_at datetimeoffset(7) NULL,
            {Key(table)}PRIMARY KEY (scope_key, schedule_id, generation_id),
            {Check(
            table,
            "json"
        )}CHECK (ISJSON(definition, VALUE) = 1 AND ISJSON(progress, VALUE) = 1),
            {Check(table, "state")}CHECK (state IN (1, 2, 3))
        );
        """;

    /// <summary>Verifies that a live recurring-generation table has everything the DDL of
    /// <see cref="CreateRecurringIntentTableSql"/> gives it.</summary>
    /// <param name="connection">An open connection with no transaction on it, neither one begun
    /// through the driver nor one begun with SQL text.</param>
    /// <param name="table">The live recurring-generation table.</param>
    /// <param name="cancellationToken">Cancels the comparison.</param>
    /// <returns>A task that completes when the table lacks nothing.</returns>
    /// <exception cref="ArgumentException">A name is longer than 128 UTF-16 code units.</exception>
    /// <exception cref="InvalidOperationException">The table differs, and the message lists every
    /// difference; or the connection has a transaction or is not open; or an ambient transaction is
    /// current; or the login lacks <c>VIEW DEFINITION</c> on the table; or the database has a
    /// compatibility level below 110.</exception>
    /// <exception cref="DbException">SQL Server refused a statement.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the comparison
    /// completed.</exception>
    public static Task VerifyRecurringIntentTableAsync(
        DbConnection connection,
        StorageTable table,
        CancellationToken cancellationToken = default
    ) =>
        StorageVerifications.VerifyAsync(
            [SqlServerMessagingTables.RecurringIntent(table)],
            connection,
            cancellationToken
        );

    /// <summary>The DDL of one workflow table.</summary>
    /// <param name="table">The workflow table.</param>
    /// <returns>A CREATE TABLE statement.</returns>
    /// <exception cref="ArgumentException">A name is longer than 128 UTF-16 code units.</exception>
    public static string CreateWorkflowTableSql(StorageTable table) =>
        $"""
        CREATE TABLE {SqlServerSql.Quote(table)} (
            workflow_type nvarchar(256) COLLATE {SqlServerSql.KeyCollation} NOT NULL,
            id uniqueidentifier NOT NULL,
            tenant_key nvarchar(256) COLLATE {SqlServerSql.KeyCollation} NULL,
            definition_version int NOT NULL,
            version bigint NOT NULL,
            status int NOT NULL,
            continuation_name nvarchar(max) NULL,
            pending_command_id uniqueidentifier NULL,
            initial_input nvarchar(max) NOT NULL,
            state nvarchar(max) NOT NULL,
            operations nvarchar(max) NOT NULL,
            completed_at datetimeoffset(7) NULL,
            {Key(table)}PRIMARY KEY (workflow_type, id),
            {Check(table, "versions")}CHECK (definition_version > 0 AND version > 0),
            {Check(table, "json")}CHECK (ISJSON(initial_input, VALUE) = 1 AND ISJSON(state, VALUE) = 1 AND ISJSON(operations, VALUE) = 1),
            {Check(
            table,
            "continuation"
        )}CHECK ((status = 2 AND continuation_name IS NULL) OR (status IN (1, 3) AND continuation_name IS NOT NULL)),
            {Check(
            table,
            "pending_command"
        )}CHECK ((status = 1 AND pending_command_id IS NOT NULL) OR (status <> 1 AND pending_command_id IS NULL))
        );
        """;

    /// <summary>Verifies that a live workflow table has everything the DDL of
    /// <see cref="CreateWorkflowTableSql"/> gives it.</summary>
    /// <param name="connection">An open connection with no transaction on it, neither one begun
    /// through the driver nor one begun with SQL text.</param>
    /// <param name="table">The live workflow table.</param>
    /// <param name="cancellationToken">Cancels the comparison.</param>
    /// <returns>A task that completes when the table lacks nothing.</returns>
    /// <exception cref="ArgumentException">A name is longer than 128 UTF-16 code units.</exception>
    /// <exception cref="InvalidOperationException">The table differs, and the message lists every
    /// difference; or the connection has a transaction or is not open; or an ambient transaction is
    /// current; or the login lacks <c>VIEW DEFINITION</c> on the table; or the database has a
    /// compatibility level below 110.</exception>
    /// <exception cref="DbException">SQL Server refused a statement.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the comparison
    /// completed.</exception>
    public static Task VerifyWorkflowTableAsync(
        DbConnection connection,
        StorageTable table,
        CancellationToken cancellationToken = default
    ) =>
        StorageVerifications.VerifyAsync(
            [SqlServerMessagingTables.Workflow(table)],
            connection,
            cancellationToken
        );

    // The clauses that name the constraints in the DDL text.
    private static string Key(StorageTable table) => SqlServerSql.Constraint("pk_", table);

    private static string Check(StorageTable table, string subject) =>
        SqlServerSql.Constraint("ck_", table, "_" + subject);

    private static string Default(StorageTable table, string column) =>
        SqlServerSql.Constraint("df_", table, "_" + column);
}
