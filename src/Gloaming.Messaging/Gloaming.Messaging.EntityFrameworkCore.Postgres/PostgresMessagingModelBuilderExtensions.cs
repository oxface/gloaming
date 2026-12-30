using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.EntityFrameworkCore.Postgres;

/// <summary>Adds the PostgreSQL Messaging tables to an EF model, so that the application's
/// migrations create and alter them.</summary>
/// <remarks>
/// <para>
/// The mapping is for migrations only. It has no row class and no <c>DbSet</c>, and Gloaming keeps
/// writing the rows with SQL on the caller's transaction. Each method describes the table
/// that <c>PostgresMessagingSchema</c> of <c>Gloaming.Messaging.Postgres</c> returns as DDL text,
/// down to the names of its keys and indexes.
/// </para>
/// <para>
/// To add a row security policy or another setting to a table, take its entity from the model by
/// name, as in <c>model.Entity("Gloaming.Outbox:app.outbox")</c>. A property is named like its
/// column, in PascalCase, as in <c>TenantKey</c> for <c>tenant_key</c>, and keeps that name when a
/// later version renames the column.
/// </para>
/// </remarks>
public static class PostgresMessagingModelBuilderExtensions
{
    // The consumer's migration snapshot stores each property name. When a column is renamed, change
    // the column name and keep the property name: EF then renames the column. With a new property
    // name EF pairs the column with any new one of its type, or drops it with its data and adds
    // another.

    private const string Time = "timestamp with time zone";
    private const string KeyText = "character varying(256)";
    private const string Clock = "clock_timestamp()";

    /// <summary>Maps one outbox table.</summary>
    /// <remarks>Its entity is named <c>Gloaming.Outbox:schema.name</c>.</remarks>
    /// <param name="model">The model of the context whose migrations own the table.</param>
    /// <param name="table">The outbox table.</param>
    /// <returns>The same model builder.</returns>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes.</exception>
    public static ModelBuilder ConfigurePostgresOutboxTable(
        this ModelBuilder model,
        StorageTable table
    )
    {
        var mapped = new MappedTable(model, "Outbox", table);
        mapped.Required<Guid>("MessageId", "message_id", "uuid");
        mapped.Required<string>("RouteKey", "route_key", KeyText).UseCollation("C");
        mapped.Required<string>("MessageName", "message_name", "text");
        mapped.Required<int>("SchemaVersion", "schema_version", "integer");
        mapped.Required<string>("Payload", "payload", "jsonb");
        mapped.Optional<string>("TenantKey", "tenant_key", "text");
        mapped.Optional<string>("CorrelationId", "correlation_id", "text");
        mapped.Optional<string>("CausationId", "causation_id", "text");
        mapped.Optional<string>("TraceParent", "trace_parent", "text");
        mapped.Optional<string>("TraceState", "trace_state", "text");
        mapped.Required<DateTimeOffset>("QueuedAt", "queued_at", Time).HasDefaultValueSql(Clock);
        mapped
            .Required<DateTimeOffset>("AvailableAt", "available_at", Time)
            .HasDefaultValueSql(Clock);
        mapped.Optional<DateTimeOffset?>("DispatchedAt", "dispatched_at", Time);
        mapped.Optional<Guid?>("LeaseToken", "lease_token", "uuid");
        mapped.Optional<DateTimeOffset?>("LeaseUntil", "lease_until", Time);
        mapped.Required<long>("Attempts", "attempts", "bigint");
        mapped.Required<long>("Revision", "revision", "bigint").HasDefaultValue(0L);
        mapped.Required<long>("FailureCount", "failure_count", "bigint").HasDefaultValue(0L);
        mapped
            .Required<long>("FailuresSinceRedrive", "failures_since_redrive", "bigint")
            .HasDefaultValue(0L);
        mapped.Optional<DateTimeOffset?>("LastFailedAt", "last_failed_at", Time);
        mapped.Optional<string>("LastFailureCode", "last_failure_code", "character varying(128)");
        mapped.Optional<DateTimeOffset?>("DeadLetteredAt", "dead_lettered_at", Time);
        mapped.Required<long>("RedriveCount", "redrive_count", "bigint").HasDefaultValue(0L);
        mapped.Optional<DateTimeOffset?>("LastRedrivenAt", "last_redriven_at", Time);

        mapped.Key("MessageId");
        mapped.Check("ck_outbox_attempts", "attempts >= 0");
        mapped.Check(
            "ck_outbox_failure_metadata",
            "(failure_count = 0 AND last_failed_at IS NULL AND last_failure_code IS NULL AND dead_lettered_at IS NULL) OR (failure_count > 0 AND last_failed_at IS NOT NULL AND last_failure_code IS NOT NULL AND length(btrim(last_failure_code)) > 0)"
        );
        mapped.Check("ck_outbox_lease", "(lease_token IS NULL) = (lease_until IS NULL)");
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
        mapped
            .Index("AvailableAt", "QueuedAt", "MessageId")
            .HasFilter("dispatched_at IS NULL AND dead_lettered_at IS NULL");
        mapped
            .Index("RouteKey", "DeadLetteredAt", "MessageId")
            .HasFilter("dispatched_at IS NULL AND dead_lettered_at IS NOT NULL");
        mapped
            .Index("RouteKey", "DispatchedAt", "MessageId")
            .HasFilter("dispatched_at IS NOT NULL");
        return model;
    }

    /// <summary>Maps one inbox table.</summary>
    /// <remarks>Its entity is named <c>Gloaming.Inbox:schema.name</c>.</remarks>
    /// <param name="model">The model of the context whose migrations own the table.</param>
    /// <param name="table">The inbox table.</param>
    /// <returns>The same model builder.</returns>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes.</exception>
    public static ModelBuilder ConfigurePostgresInboxTable(
        this ModelBuilder model,
        StorageTable table
    )
    {
        var mapped = new MappedTable(model, "Inbox", table);
        mapped.Required<string>("SubscriptionKey", "subscription_key", KeyText).UseCollation("C");
        mapped.Required<string>("ProducerKey", "producer_key", KeyText).UseCollation("C");
        mapped.Required<Guid>("MessageId", "message_id", "uuid");
        mapped
            .Required<Guid>("ReceiptId", "receipt_id", "uuid")
            .HasDefaultValueSql("gen_random_uuid()");
        mapped.Required<string>("MessageName", "message_name", "text");
        mapped.Required<int>("SchemaVersion", "schema_version", "integer");
        mapped.Required<string>("Payload", "payload", "jsonb");
        mapped.Optional<string>("TenantKey", "tenant_key", "text");
        mapped.Optional<string>("CorrelationId", "correlation_id", "text");
        mapped.Optional<string>("CausationId", "causation_id", "text");
        mapped.Optional<string>("TraceParent", "trace_parent", "text");
        mapped.Optional<string>("TraceState", "trace_state", "text");
        mapped
            .Required<DateTimeOffset>("ReceivedAt", "received_at", Time)
            .HasDefaultValueSql(Clock);
        mapped
            .Required<DateTimeOffset>("AvailableAt", "available_at", Time)
            .HasDefaultValueSql(Clock);
        mapped.Optional<DateTimeOffset?>("ProcessedAt", "processed_at", Time);
        mapped.Required<long>("Revision", "revision", "bigint").HasDefaultValue(0L);
        mapped.Required<long>("FailureCount", "failure_count", "bigint").HasDefaultValue(0L);
        mapped
            .Required<long>("FailuresSinceRedrive", "failures_since_redrive", "bigint")
            .HasDefaultValue(0L);
        mapped.Optional<DateTimeOffset?>("LastFailedAt", "last_failed_at", Time);
        mapped.Optional<string>("LastFailureCode", "last_failure_code", "character varying(128)");
        mapped.Optional<DateTimeOffset?>("DeadLetteredAt", "dead_lettered_at", Time);
        mapped.Required<long>("RedriveCount", "redrive_count", "bigint").HasDefaultValue(0L);
        mapped.Optional<DateTimeOffset?>("LastRedrivenAt", "last_redriven_at", Time);

        mapped.Key("SubscriptionKey", "ProducerKey", "MessageId");
        mapped.Check(
            "ck_inbox_failure_metadata",
            "(failure_count = 0 AND last_failed_at IS NULL AND last_failure_code IS NULL AND dead_lettered_at IS NULL) OR (failure_count > 0 AND last_failed_at IS NOT NULL AND last_failure_code IS NOT NULL AND length(btrim(last_failure_code)) > 0)"
        );
        mapped.Check(
            "ck_inbox_receipt",
            "receipt_id <> '00000000-0000-0000-0000-000000000000'::uuid"
        );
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
        mapped
            .Index("SubscriptionKey", "AvailableAt", "ReceivedAt")
            .HasFilter("processed_at IS NULL AND dead_lettered_at IS NULL");
        mapped
            .Index("SubscriptionKey", "ProducerKey", "DeadLetteredAt", "MessageId")
            .HasFilter("processed_at IS NULL AND dead_lettered_at IS NOT NULL");
        mapped
            .Index("SubscriptionKey", "ProducerKey", "ProcessedAt", "MessageId")
            .HasFilter("processed_at IS NOT NULL AND dead_lettered_at IS NULL");
        return model;
    }

    /// <summary>Maps one due-intent table.</summary>
    /// <remarks>Its entity is named <c>Gloaming.DueIntent:schema.name</c>.</remarks>
    /// <param name="model">The model of the context whose migrations own the table.</param>
    /// <param name="table">The due-intent table.</param>
    /// <returns>The same model builder.</returns>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes.</exception>
    public static ModelBuilder ConfigurePostgresDueIntentTable(
        this ModelBuilder model,
        StorageTable table
    )
    {
        var mapped = new MappedTable(model, "DueIntent", table);
        mapped.Required<string>("ScopeKey", "scope_key", KeyText).UseCollation("C");
        mapped.Required<Guid>("ScheduleId", "schedule_id", "uuid");
        mapped.Required<Guid>("OccurrenceId", "occurrence_id", "uuid");
        mapped.Required<DateTimeOffset>("DueAt", "due_at", Time);
        mapped.Required<int>("State", "state", "integer");
        mapped.Optional<DateTimeOffset?>("ClosedAt", "closed_at", Time);
        mapped.Required<Guid>("MessageId", "message_id", "uuid");
        mapped.Required<string>("RouteKey", "route_key", KeyText).UseCollation("C");
        mapped.Required<string>("MessageName", "message_name", "text");
        mapped.Required<int>("SchemaVersion", "schema_version", "integer");
        mapped.Required<string>("Payload", "payload", "jsonb");
        mapped.Optional<string>("TenantKey", "tenant_key", "text");
        mapped.Optional<string>("CorrelationId", "correlation_id", "text");
        mapped.Optional<string>("CausationId", "causation_id", "text");
        mapped.Optional<string>("TraceParent", "trace_parent", "text");
        mapped.Optional<string>("TraceState", "trace_state", "text");

        mapped.Key("ScopeKey", "ScheduleId", "OccurrenceId");
        mapped.Check("ck_due_intent_closed", "(state = 1) = (closed_at IS NULL)");
        mapped.Check("ck_due_intent_schema", "schema_version > 0");
        mapped.Check("ck_due_intent_state", "state IN (1, 2, 3)");
        mapped.Index("MessageId").IsUnique();
        mapped.Index("ScopeKey", "DueAt", "ScheduleId", "OccurrenceId").HasFilter("state = 1");
        mapped
            .Index("ScopeKey", "ClosedAt", "ScheduleId", "OccurrenceId")
            .HasFilter("closed_at IS NOT NULL");
        return model;
    }

    /// <summary>Maps one pair of contribution tables.</summary>
    /// <remarks>Their entities are named <c>Gloaming.ContributionSet:schema.name</c> and
    /// <c>Gloaming.Contribution:schema.name</c>.</remarks>
    /// <param name="model">The model of the context whose migrations own the tables.</param>
    /// <param name="sets">The set table.</param>
    /// <param name="contributions">The contribution table, which references the set table.</param>
    /// <returns>The same model builder.</returns>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes.</exception>
    public static ModelBuilder ConfigurePostgresContributionTables(
        this ModelBuilder model,
        StorageTable sets,
        StorageTable contributions
    )
    {
        var set = new MappedTable(model, "ContributionSet", sets);
        set.Required<string>("ScopeKey", "scope_key", KeyText).UseCollation("C");
        set.Required<Guid>("WorkId", "work_id", "uuid");
        set.Required<Guid>("GenerationId", "generation_id", "uuid");
        set.Required<string>("Expected", "expected", "jsonb");
        set.Required<string>("Completion", "completion", "jsonb");
        set.Optional<DateTimeOffset?>("DueAt", "due_at", Time);
        set.Optional<string>("TimeoutSignal", "timeout_signal", "jsonb");
        set.Optional<string>("TimeoutOutcome", "timeout_outcome", "jsonb");
        set.Required<int>("State", "state", "integer");
        set.Optional<DateTimeOffset?>("ClosedAt", "closed_at", Time);

        set.Key("ScopeKey", "WorkId", "GenerationId");
        set.Check("ck_contribution_set_state", "state IN (1, 2, 3)");
        set.Check(
            "ck_contribution_set_timeout",
            "(due_at IS NULL) = (timeout_signal IS NULL) AND (due_at IS NULL) = (timeout_outcome IS NULL)"
        );

        var contribution = new MappedTable(model, "Contribution", contributions);
        contribution.Required<string>("ScopeKey", "scope_key", KeyText).UseCollation("C");
        contribution.Required<Guid>("WorkId", "work_id", "uuid");
        contribution.Required<Guid>("GenerationId", "generation_id", "uuid");
        contribution.Required<string>("ContributorId", "contributor_id", KeyText).UseCollation("C");
        contribution.Required<string>("Name", "name", "text");
        contribution.Required<int>("SchemaVersion", "schema_version", "integer");
        contribution.Required<string>("Payload", "payload", "jsonb");

        contribution.Key("ScopeKey", "WorkId", "GenerationId", "ContributorId");
        contribution.Check("ck_contribution_schema", "schema_version > 0");
        contribution.References(set, "ScopeKey", "WorkId", "GenerationId");
        return model;
    }

    /// <summary>Maps one recurring-generation table.</summary>
    /// <remarks>Its entity is named <c>Gloaming.RecurringIntent:schema.name</c>. The table needs
    /// PostgreSQL 16 or later, for the <c>IS JSON</c> predicate of its check.</remarks>
    /// <param name="model">The model of the context whose migrations own the table.</param>
    /// <param name="table">The recurring-generation table.</param>
    /// <returns>The same model builder.</returns>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes.</exception>
    public static ModelBuilder ConfigurePostgresRecurringIntentTable(
        this ModelBuilder model,
        StorageTable table
    )
    {
        var mapped = new MappedTable(model, "RecurringIntent", table);
        mapped.Required<string>("ScopeKey", "scope_key", KeyText).UseCollation("C");
        mapped.Required<Guid>("ScheduleId", "schedule_id", "uuid");
        mapped.Required<Guid>("GenerationId", "generation_id", "uuid");
        mapped.Required<string>("Definition", "definition", "text");
        mapped.Required<string>("Progress", "progress", "text");
        mapped.Required<int>("State", "state", "integer");
        mapped.Optional<DateTimeOffset?>("StoppedAt", "stopped_at", Time);

        mapped.Key("ScopeKey", "ScheduleId", "GenerationId");
        mapped.Check("ck_recurrence_json", "definition IS JSON AND progress IS JSON");
        mapped.Check("ck_recurrence_state", "state IN (1, 2, 3)");
        return model;
    }

    /// <summary>Maps one workflow table.</summary>
    /// <remarks>Its entity is named <c>Gloaming.Workflow:schema.name</c>.</remarks>
    /// <param name="model">The model of the context whose migrations own the table.</param>
    /// <param name="table">The workflow table.</param>
    /// <returns>The same model builder.</returns>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes.</exception>
    public static ModelBuilder ConfigurePostgresWorkflowTable(
        this ModelBuilder model,
        StorageTable table
    )
    {
        var mapped = new MappedTable(model, "Workflow", table);
        mapped.Required<string>("WorkflowType", "workflow_type", KeyText).UseCollation("C");
        mapped.Required<Guid>("Id", "id", "uuid");
        mapped.Optional<string>("TenantKey", "tenant_key", KeyText).UseCollation("C");
        mapped.Required<int>("DefinitionVersion", "definition_version", "integer");
        mapped.Required<long>("Version", "version", "bigint");
        mapped.Required<int>("Status", "status", "integer");
        mapped.Optional<string>("ContinuationName", "continuation_name", "text");
        mapped.Optional<Guid?>("PendingCommandId", "pending_command_id", "uuid");
        mapped.Required<string>("InitialInput", "initial_input", "jsonb");
        mapped.Required<string>("State", "state", "jsonb");
        mapped.Required<string>("Operations", "operations", "jsonb");
        mapped.Optional<DateTimeOffset?>("CompletedAt", "completed_at", Time);

        mapped.Key("WorkflowType", "Id");
        mapped.Check(
            "ck_workflow_continuation",
            "(status = 2 AND continuation_name IS NULL) OR (status IN (1, 3) AND continuation_name IS NOT NULL)"
        );
        mapped.Check(
            "ck_workflow_pending_command",
            "(status = 1 AND pending_command_id IS NOT NULL) OR (status <> 1 AND pending_command_id IS NULL)"
        );
        mapped.Check("ck_workflow_versions", "definition_version > 0 AND version > 0");
        return model;
    }
}
