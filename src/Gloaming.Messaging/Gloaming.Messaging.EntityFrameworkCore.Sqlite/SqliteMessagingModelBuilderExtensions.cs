using Gloaming.EntityFrameworkCore.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.EntityFrameworkCore.Sqlite;

/// <summary>Adds the SQLite Messaging tables to an EF model, so that the application's migrations
/// create and alter them.</summary>
/// <remarks>
/// <para>
/// The mapping is for migrations only. It has no row class and no <c>DbSet</c>, and Gloaming keeps
/// writing the rows with SQL on the caller's transaction. Each method describes the table that
/// <c>SqliteMessagingSchema</c> of <c>Gloaming.Messaging.Sqlite</c> returns as DDL text, down to
/// the names of its indexes. EF writes no <c>STRICT</c> of its own, so the context's options need
/// <see cref="SqliteStrictTablesDbContextOptionsBuilderExtensions.UseSqliteStrictTables(DbContextOptionsBuilder)"/>,
/// and each method throws without it.
/// </para>
/// <para>
/// To add another setting to a table, take its entity from the model by name, as in
/// <c>model.Entity("Gloaming.Outbox:main.outbox")</c>. A property is named like its column, in
/// PascalCase, as in <c>TenantKey</c> for <c>tenant_key</c>, and keeps that name when a later
/// version renames the column.
/// </para>
/// </remarks>
public static class SqliteMessagingModelBuilderExtensions
{
    // The consumer's migration snapshot stores each property name. When a column is renamed, change
    // the column name and keep the property name: EF then renames the column. With a new property
    // name EF pairs the column with any new one of its type, or drops it with its data and adds
    // another.

    private const string Text = "TEXT";
    private const string Integer = "INTEGER";

    // The host clock in whole Unix milliseconds, in the words of the DDL text.
    private const string Now =
        "CAST(ROUND((julianday('now') - 2440587.5) * 86400000.0) AS INTEGER)";

    // The form in which the stores write an identifier, in the words of the DDL text.
    private const string Id = "replace('hhhhhhhh-hhhh-hhhh-hhhh-hhhhhhhhhhhh', 'h', '[0-9a-f]')";

    /// <summary>Maps one outbox table.</summary>
    /// <remarks>Its entity is named <c>Gloaming.Outbox:main.name</c>.</remarks>
    /// <param name="model">The model of the context whose migrations own the table.</param>
    /// <param name="table">The outbox table.</param>
    /// <returns>The same model builder.</returns>
    /// <exception cref="ArgumentException">A schema is not <c>main</c>, or a name starts with
    /// <c>sqlite_</c>.</exception>
    /// <exception cref="InvalidOperationException">The options of the context do not have
    /// <c>UseSqliteStrictTables</c>.</exception>
    public static ModelBuilder ConfigureSqliteOutboxTable(
        this ModelBuilder model,
        StorageTable table
    )
    {
        var mapped = new MappedTable(model, "Outbox", table);
        mapped.Required<string>("MessageId", "message_id", Text);
        mapped.Required<string>("RouteKey", "route_key", Text);
        mapped.Required<string>("MessageName", "message_name", Text);
        mapped.Required<int>("SchemaVersion", "schema_version", Integer);
        mapped.Required<string>("Payload", "payload", Text);
        mapped.Optional<string>("TenantKey", "tenant_key", Text);
        mapped.Optional<string>("CorrelationId", "correlation_id", Text);
        mapped.Optional<string>("CausationId", "causation_id", Text);
        mapped.Optional<string>("TraceParent", "trace_parent", Text);
        mapped.Optional<string>("TraceState", "trace_state", Text);
        mapped.Required<long>("QueuedAt", "queued_at", Integer).HasDefaultValueSql(Now);
        mapped.Required<long>("AvailableAt", "available_at", Integer).HasDefaultValueSql(Now);
        mapped.Optional<long?>("DispatchedAt", "dispatched_at", Integer);
        mapped.Optional<string>("LeaseToken", "lease_token", Text);
        mapped.Optional<long?>("LeaseUntil", "lease_until", Integer);
        mapped.Required<long>("Attempts", "attempts", Integer);
        mapped.Required<long>("Revision", "revision", Integer).HasDefaultValue(0L);
        mapped.Required<long>("FailureCount", "failure_count", Integer).HasDefaultValue(0L);
        mapped
            .Required<long>("FailuresSinceRedrive", "failures_since_redrive", Integer)
            .HasDefaultValue(0L);
        mapped.Optional<long?>("LastFailedAt", "last_failed_at", Integer);
        mapped.Optional<string>("LastFailureCode", "last_failure_code", Text);
        mapped.Optional<long?>("DeadLetteredAt", "dead_lettered_at", Integer);
        mapped.Required<long>("RedriveCount", "redrive_count", Integer).HasDefaultValue(0L);
        mapped.Optional<long?>("LastRedrivenAt", "last_redriven_at", Integer);

        mapped.Key("MessageId");
        mapped.Check("ck_outbox_attempts", "attempts >= 0");
        mapped.Check(
            "ck_outbox_failure_metadata",
            "(failure_count = 0 AND last_failed_at IS NULL AND last_failure_code IS NULL AND dead_lettered_at IS NULL) OR (failure_count > 0 AND last_failed_at IS NOT NULL AND last_failure_code IS NOT NULL AND length(trim(last_failure_code, ' ')) > 0 AND length(last_failure_code) <= 128)"
        );
        mapped.Check("ck_outbox_id_format", $"message_id GLOB {Id}");
        mapped.Check("ck_outbox_lease", "(lease_token IS NULL) = (lease_until IS NULL)");
        mapped.Check("ck_outbox_payload", "json_valid(payload)");
        mapped.Check(
            "ck_outbox_recovery_counts",
            "revision >= 0 AND failure_count >= 0 AND failures_since_redrive >= 0 AND failures_since_redrive <= failure_count AND failure_count <= attempts AND redrive_count >= 0"
        );
        mapped.Check(
            "ck_outbox_recovery_state",
            "(dispatched_at IS NULL OR dead_lettered_at IS NULL) AND ((dispatched_at IS NULL AND dead_lettered_at IS NULL) OR lease_token IS NULL)"
        );
        mapped.Check(
            "ck_outbox_redrive_metadata",
            "(redrive_count = 0 AND last_redriven_at IS NULL) OR (redrive_count > 0 AND last_redriven_at IS NOT NULL)"
        );
        mapped.Check("ck_outbox_schema", "schema_version > 0");
        mapped.Index(
            "pending",
            "dispatched_at IS NULL AND dead_lettered_at IS NULL",
            "AvailableAt",
            "QueuedAt"
        );
        mapped.Index(
            "dead_letters",
            "dispatched_at IS NULL AND dead_lettered_at IS NOT NULL",
            "RouteKey",
            "DeadLetteredAt",
            "MessageId"
        );
        mapped.Index(
            "dispatched",
            "dispatched_at IS NOT NULL",
            "RouteKey",
            "DispatchedAt",
            "MessageId"
        );
        return model;
    }

    /// <summary>Maps one inbox table.</summary>
    /// <remarks>Its entity is named <c>Gloaming.Inbox:main.name</c>.</remarks>
    /// <param name="model">The model of the context whose migrations own the table.</param>
    /// <param name="table">The inbox table.</param>
    /// <returns>The same model builder.</returns>
    /// <exception cref="ArgumentException">A schema is not <c>main</c>, or a name starts with
    /// <c>sqlite_</c>.</exception>
    /// <exception cref="InvalidOperationException">The options of the context do not have
    /// <c>UseSqliteStrictTables</c>.</exception>
    public static ModelBuilder ConfigureSqliteInboxTable(
        this ModelBuilder model,
        StorageTable table
    )
    {
        var mapped = new MappedTable(model, "Inbox", table);
        mapped.Required<string>("SubscriptionKey", "subscription_key", Text);
        mapped.Required<string>("ProducerKey", "producer_key", Text);
        mapped.Required<string>("MessageId", "message_id", Text);
        mapped.Required<string>("ReceiptId", "receipt_id", Text);
        mapped.Required<string>("MessageName", "message_name", Text);
        mapped.Required<int>("SchemaVersion", "schema_version", Integer);
        mapped.Required<string>("Payload", "payload", Text);
        mapped.Optional<string>("TenantKey", "tenant_key", Text);
        mapped.Optional<string>("CorrelationId", "correlation_id", Text);
        mapped.Optional<string>("CausationId", "causation_id", Text);
        mapped.Optional<string>("TraceParent", "trace_parent", Text);
        mapped.Optional<string>("TraceState", "trace_state", Text);
        mapped.Required<long>("ReceivedAt", "received_at", Integer).HasDefaultValueSql(Now);
        mapped.Required<long>("AvailableAt", "available_at", Integer).HasDefaultValueSql(Now);
        mapped.Optional<long?>("ProcessedAt", "processed_at", Integer);
        mapped.Required<long>("Revision", "revision", Integer).HasDefaultValue(0L);
        mapped.Required<long>("FailureCount", "failure_count", Integer).HasDefaultValue(0L);
        mapped
            .Required<long>("FailuresSinceRedrive", "failures_since_redrive", Integer)
            .HasDefaultValue(0L);
        mapped.Optional<long?>("LastFailedAt", "last_failed_at", Integer);
        mapped.Optional<string>("LastFailureCode", "last_failure_code", Text);
        mapped.Optional<long?>("DeadLetteredAt", "dead_lettered_at", Integer);
        mapped.Required<long>("RedriveCount", "redrive_count", Integer).HasDefaultValue(0L);
        mapped.Optional<long?>("LastRedrivenAt", "last_redriven_at", Integer);

        mapped.Key("SubscriptionKey", "ProducerKey", "MessageId");
        mapped.Check(
            "ck_inbox_failure_metadata",
            "(failure_count = 0 AND last_failed_at IS NULL AND last_failure_code IS NULL AND dead_lettered_at IS NULL) OR (failure_count > 0 AND last_failed_at IS NOT NULL AND last_failure_code IS NOT NULL AND length(trim(last_failure_code, ' ')) > 0 AND length(last_failure_code) <= 128)"
        );
        mapped.Check("ck_inbox_id_format", $"message_id GLOB {Id} AND receipt_id GLOB {Id}");
        mapped.Check("ck_inbox_payload", "json_valid(payload)");
        mapped.Check("ck_inbox_receipt", "receipt_id <> '00000000-0000-0000-0000-000000000000'");
        mapped.Check(
            "ck_inbox_recovery_counts",
            "revision >= 0 AND failure_count >= 0 AND failures_since_redrive >= 0 AND failures_since_redrive <= failure_count AND redrive_count >= 0"
        );
        mapped.Check("ck_inbox_recovery_state", "processed_at IS NULL OR dead_lettered_at IS NULL");
        mapped.Check(
            "ck_inbox_redrive_metadata",
            "(redrive_count = 0 AND last_redriven_at IS NULL) OR (redrive_count > 0 AND last_redriven_at IS NOT NULL)"
        );
        mapped.Check("ck_inbox_schema", "schema_version > 0");
        mapped.Index(
            "pending",
            "processed_at IS NULL AND dead_lettered_at IS NULL",
            "SubscriptionKey",
            "AvailableAt",
            "ReceivedAt"
        );
        mapped.Index(
            "dead_letters",
            "processed_at IS NULL AND dead_lettered_at IS NOT NULL",
            "SubscriptionKey",
            "ProducerKey",
            "DeadLetteredAt",
            "MessageId"
        );
        mapped.Index(
            "processed",
            "processed_at IS NOT NULL AND dead_lettered_at IS NULL",
            "SubscriptionKey",
            "ProducerKey",
            "ProcessedAt",
            "MessageId"
        );
        return model;
    }

    /// <summary>Maps one due-intent table.</summary>
    /// <remarks>Its entity is named <c>Gloaming.DueIntent:main.name</c>.</remarks>
    /// <param name="model">The model of the context whose migrations own the table.</param>
    /// <param name="table">The due-intent table.</param>
    /// <returns>The same model builder.</returns>
    /// <exception cref="ArgumentException">A schema is not <c>main</c>, or a name starts with
    /// <c>sqlite_</c>.</exception>
    /// <exception cref="InvalidOperationException">The options of the context do not have
    /// <c>UseSqliteStrictTables</c>.</exception>
    public static ModelBuilder ConfigureSqliteDueIntentTable(
        this ModelBuilder model,
        StorageTable table
    )
    {
        var mapped = new MappedTable(model, "DueIntent", table);
        mapped.Required<string>("ScopeKey", "scope_key", Text);
        mapped.Required<string>("ScheduleId", "schedule_id", Text);
        mapped.Required<string>("OccurrenceId", "occurrence_id", Text);
        mapped.Required<long>("DueAt", "due_at", Integer);
        mapped.Required<int>("State", "state", Integer);
        mapped.Optional<long?>("ClosedAt", "closed_at", Integer);
        mapped.Required<string>("MessageId", "message_id", Text);
        mapped.Required<string>("RouteKey", "route_key", Text);
        mapped.Required<string>("MessageName", "message_name", Text);
        mapped.Required<int>("SchemaVersion", "schema_version", Integer);
        mapped.Required<string>("Payload", "payload", Text);
        mapped.Optional<string>("TenantKey", "tenant_key", Text);
        mapped.Optional<string>("CorrelationId", "correlation_id", Text);
        mapped.Optional<string>("CausationId", "causation_id", Text);
        mapped.Optional<string>("TraceParent", "trace_parent", Text);
        mapped.Optional<string>("TraceState", "trace_state", Text);

        mapped.Key("ScopeKey", "ScheduleId", "OccurrenceId");
        mapped.Unique("MessageId");
        mapped.Check("ck_due_intent_closed", "(state = 1) = (closed_at IS NULL)");
        mapped.Check(
            "ck_due_intent_id_format",
            $"schedule_id GLOB {Id} AND occurrence_id GLOB {Id} AND message_id GLOB {Id}"
        );
        mapped.Check("ck_due_intent_payload", "json_valid(payload)");
        mapped.Check("ck_due_intent_schema", "schema_version > 0");
        mapped.Check("ck_due_intent_state", "state IN (1, 2, 3)");
        mapped.Index("pending", "state = 1", "ScopeKey", "DueAt", "ScheduleId", "OccurrenceId");
        mapped.Index(
            "closed",
            "closed_at IS NOT NULL",
            "ScopeKey",
            "ClosedAt",
            "ScheduleId",
            "OccurrenceId"
        );
        return model;
    }

    /// <summary>Maps one pair of contribution tables.</summary>
    /// <remarks>Their entities are named <c>Gloaming.ContributionSet:main.name</c> and
    /// <c>Gloaming.Contribution:main.name</c>.</remarks>
    /// <param name="model">The model of the context whose migrations own the tables.</param>
    /// <param name="sets">The set table.</param>
    /// <param name="contributions">The contribution table, which references the set table.</param>
    /// <returns>The same model builder.</returns>
    /// <exception cref="ArgumentException">A schema is not <c>main</c>, or a name starts with
    /// <c>sqlite_</c>.</exception>
    /// <exception cref="InvalidOperationException">The options of the context do not have
    /// <c>UseSqliteStrictTables</c>.</exception>
    public static ModelBuilder ConfigureSqliteContributionTables(
        this ModelBuilder model,
        StorageTable sets,
        StorageTable contributions
    )
    {
        var set = new MappedTable(model, "ContributionSet", sets);
        set.Required<string>("ScopeKey", "scope_key", Text);
        set.Required<string>("WorkId", "work_id", Text);
        set.Required<string>("GenerationId", "generation_id", Text);
        set.Required<string>("Expected", "expected", Text);
        set.Required<string>("Completion", "completion", Text);
        set.Optional<long?>("DueAt", "due_at", Integer);
        set.Optional<string>("TimeoutSignal", "timeout_signal", Text);
        set.Optional<string>("TimeoutOutcome", "timeout_outcome", Text);
        set.Required<int>("State", "state", Integer);
        set.Optional<long?>("ClosedAt", "closed_at", Integer);

        set.Key("ScopeKey", "WorkId", "GenerationId");
        set.Check(
            "ck_contribution_set_id_format",
            $"work_id GLOB {Id} AND generation_id GLOB {Id}"
        );
        set.Check(
            "ck_contribution_set_json",
            "json_valid(expected) AND json_valid(completion) AND (timeout_signal IS NULL OR json_valid(timeout_signal)) AND (timeout_outcome IS NULL OR json_valid(timeout_outcome))"
        );
        set.Check("ck_contribution_set_state", "state IN (1, 2, 3)");
        set.Check(
            "ck_contribution_set_timeout",
            "(due_at IS NULL) = (timeout_signal IS NULL) AND (due_at IS NULL) = (timeout_outcome IS NULL)"
        );

        var contribution = new MappedTable(model, "Contribution", contributions);
        contribution.Required<string>("ScopeKey", "scope_key", Text);
        contribution.Required<string>("WorkId", "work_id", Text);
        contribution.Required<string>("GenerationId", "generation_id", Text);
        contribution.Required<string>("ContributorId", "contributor_id", Text);
        contribution.Required<string>("Name", "name", Text);
        contribution.Required<int>("SchemaVersion", "schema_version", Integer);
        contribution.Required<string>("Payload", "payload", Text);

        contribution.Key("ScopeKey", "WorkId", "GenerationId", "ContributorId");
        contribution.References(set, "ScopeKey", "WorkId", "GenerationId");
        contribution.Check(
            "ck_contribution_id_format",
            $"work_id GLOB {Id} AND generation_id GLOB {Id}"
        );
        contribution.Check("ck_contribution_payload", "json_valid(payload)");
        contribution.Check("ck_contribution_schema", "schema_version > 0");
        return model;
    }

    /// <summary>Maps one recurring-generation table.</summary>
    /// <remarks>Its entity is named <c>Gloaming.RecurringIntent:main.name</c>.</remarks>
    /// <param name="model">The model of the context whose migrations own the table.</param>
    /// <param name="table">The recurring-generation table.</param>
    /// <returns>The same model builder.</returns>
    /// <exception cref="ArgumentException">A schema is not <c>main</c>, or a name starts with
    /// <c>sqlite_</c>.</exception>
    /// <exception cref="InvalidOperationException">The options of the context do not have
    /// <c>UseSqliteStrictTables</c>.</exception>
    public static ModelBuilder ConfigureSqliteRecurringIntentTable(
        this ModelBuilder model,
        StorageTable table
    )
    {
        var mapped = new MappedTable(model, "RecurringIntent", table);
        mapped.Required<string>("ScopeKey", "scope_key", Text);
        mapped.Required<string>("ScheduleId", "schedule_id", Text);
        mapped.Required<string>("GenerationId", "generation_id", Text);
        mapped.Required<string>("Definition", "definition", Text);
        mapped.Required<string>("Progress", "progress", Text);
        mapped.Required<int>("State", "state", Integer);
        mapped.Optional<long?>("StoppedAt", "stopped_at", Integer);

        mapped.Key("ScopeKey", "ScheduleId", "GenerationId");
        mapped.Check(
            "ck_recurrence_id_format",
            $"schedule_id GLOB {Id} AND generation_id GLOB {Id}"
        );
        mapped.Check("ck_recurrence_json", "json_valid(definition) AND json_valid(progress)");
        mapped.Check("ck_recurrence_state", "state IN (1, 2, 3)");
        return model;
    }

    /// <summary>Maps one workflow table.</summary>
    /// <remarks>Its entity is named <c>Gloaming.Workflow:main.name</c>.</remarks>
    /// <param name="model">The model of the context whose migrations own the table.</param>
    /// <param name="table">The workflow table.</param>
    /// <returns>The same model builder.</returns>
    /// <exception cref="ArgumentException">A schema is not <c>main</c>, or a name starts with
    /// <c>sqlite_</c>.</exception>
    /// <exception cref="InvalidOperationException">The options of the context do not have
    /// <c>UseSqliteStrictTables</c>.</exception>
    public static ModelBuilder ConfigureSqliteWorkflowTable(
        this ModelBuilder model,
        StorageTable table
    )
    {
        var mapped = new MappedTable(model, "Workflow", table);
        mapped.Required<string>("WorkflowType", "workflow_type", Text);
        mapped.Required<string>("Id", "id", Text);
        mapped.Optional<string>("TenantKey", "tenant_key", Text);
        mapped.Required<int>("DefinitionVersion", "definition_version", Integer);
        mapped.Required<long>("Version", "version", Integer);
        mapped.Required<int>("Status", "status", Integer);
        mapped.Optional<string>("ContinuationName", "continuation_name", Text);
        mapped.Optional<string>("PendingCommandId", "pending_command_id", Text);
        mapped.Required<string>("InitialInput", "initial_input", Text);
        mapped.Required<string>("State", "state", Text);
        mapped.Required<string>("Operations", "operations", Text);
        mapped.Optional<long?>("CompletedAt", "completed_at", Integer);

        mapped.Key("WorkflowType", "Id");
        mapped.Check(
            "ck_workflow_continuation",
            "(status = 2 AND continuation_name IS NULL) OR (status IN (1, 3) AND continuation_name IS NOT NULL)"
        );
        mapped.Check("ck_workflow_id_format", $"id GLOB {Id} AND pending_command_id GLOB {Id}");
        mapped.Check(
            "ck_workflow_json",
            "json_valid(initial_input) AND json_valid(state) AND json_valid(operations)"
        );
        mapped.Check(
            "ck_workflow_pending_command",
            "(status = 1 AND pending_command_id IS NOT NULL) OR (status <> 1 AND pending_command_id IS NULL)"
        );
        mapped.Check("ck_workflow_versions", "definition_version > 0 AND version > 0");
        return model;
    }
}
