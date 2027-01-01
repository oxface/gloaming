using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.EntityFrameworkCore.SqlServer;

/// <summary>Adds the SQL Server Messaging tables to an EF model, so that the application's
/// migrations create and alter them.</summary>
/// <remarks>
/// <para>
/// The mapping is for migrations only. It has no row class and no <c>DbSet</c>, and Gloaming keeps
/// writing the rows with SQL on the caller's transaction. Each method describes the table
/// that <c>SqlServerMessagingSchema</c> of <c>Gloaming.Messaging.SqlServer</c> returns as DDL text,
/// down to the names of its constraints and indexes.
/// </para>
/// <para>
/// To add a setting to a table, take its entity from the model by name, as in
/// <c>model.Entity("Gloaming.Outbox:app.outbox")</c>. A property is named like its column, in
/// PascalCase, as in <c>TenantKey</c> for <c>tenant_key</c>, and keeps that name when a later
/// version renames the column.
/// </para>
/// </remarks>
public static class SqlServerMessagingModelBuilderExtensions
{
    // The consumer's migration snapshot stores each property name. When a column is renamed, change
    // the column name and keep the property name: EF then renames the column. With a new property
    // name EF pairs the column with any new one of its type, or drops it with its data and adds
    // another.

    private const string Text = "nvarchar(max)";
    private const string KeyText = "nvarchar(256)";
    private const string Time = "datetimeoffset(7)";
    private const string KeyCollation = "Latin1_General_100_BIN2";
    private const string Clock = "SWITCHOFFSET(SYSDATETIMEOFFSET(), '+00:00')";

    /// <summary>Maps one outbox table.</summary>
    /// <remarks>Its entity is named <c>Gloaming.Outbox:schema.name</c>.</remarks>
    /// <param name="model">The model of the context whose migrations own the table.</param>
    /// <param name="table">The outbox table.</param>
    /// <returns>The same model builder.</returns>
    /// <exception cref="ArgumentException">A name is longer than 128 UTF-16 code units, or the
    /// table's name starts with <c>#</c>.</exception>
    public static ModelBuilder ConfigureSqlServerOutboxTable(
        this ModelBuilder model,
        StorageTable table
    )
    {
        var mapped = new MappedTable(model, "Outbox", table);
        mapped.Required<Guid>("MessageId", "message_id", "uniqueidentifier");
        mapped.Required<string>("RouteKey", "route_key", KeyText).UseCollation(KeyCollation);
        mapped.Required<string>("MessageName", "message_name", Text);
        mapped.Required<int>("SchemaVersion", "schema_version", "int");
        mapped.Required<string>("Payload", "payload", Text);
        mapped.Optional<string>("TenantKey", "tenant_key", Text);
        mapped.Optional<string>("CorrelationId", "correlation_id", Text);
        mapped.Optional<string>("CausationId", "causation_id", Text);
        mapped.Optional<string>("TraceParent", "trace_parent", Text);
        mapped.Optional<string>("TraceState", "trace_state", Text);
        mapped.Required<DateTimeOffset>("QueuedAt", "queued_at", Time, Clock);
        mapped.Required<DateTimeOffset>("AvailableAt", "available_at", Time, Clock);
        mapped.Optional<DateTimeOffset?>("DispatchedAt", "dispatched_at", Time);
        mapped.Optional<Guid?>("LeaseToken", "lease_token", "uniqueidentifier");
        mapped.Optional<DateTimeOffset?>("LeaseUntil", "lease_until", Time);
        mapped.Required<long>("Attempts", "attempts", "bigint");
        mapped.Required<long>("Revision", "revision", "bigint", "0");
        mapped.Required<long>("FailureCount", "failure_count", "bigint", "0");
        mapped.Required<long>("FailuresSinceRedrive", "failures_since_redrive", "bigint", "0");
        mapped.Optional<DateTimeOffset?>("LastFailedAt", "last_failed_at", Time);
        mapped
            .Optional<string>("LastFailureCode", "last_failure_code", "nvarchar(128)")
            .UseCollation(KeyCollation);
        mapped.Optional<DateTimeOffset?>("DeadLetteredAt", "dead_lettered_at", Time);
        mapped.Required<long>("RedriveCount", "redrive_count", "bigint", "0");
        mapped.Optional<DateTimeOffset?>("LastRedrivenAt", "last_redriven_at", Time);

        mapped.Key("MessageId");
        mapped.Check("attempts", "attempts >= 0");
        mapped.Check("payload", "ISJSON(payload, VALUE) = 1");
        mapped.Check("schema", "schema_version > 0");
        mapped.Check(
            "failure_metadata",
            "(failure_count = 0 AND last_failed_at IS NULL AND last_failure_code IS NULL AND dead_lettered_at IS NULL) OR (failure_count > 0 AND last_failed_at IS NOT NULL AND last_failure_code IS NOT NULL AND LEN(last_failure_code) > 0)"
        );
        mapped.Check(
            "lease",
            "(lease_token IS NULL AND lease_until IS NULL) OR (lease_token IS NOT NULL AND lease_until IS NOT NULL)"
        );
        mapped.Check(
            "recovery_counts",
            "revision >= 0 AND failure_count >= 0 AND failures_since_redrive >= 0 AND failures_since_redrive <= failure_count AND failure_count <= attempts AND redrive_count >= 0"
        );
        mapped.Check(
            "recovery_state",
            "(dispatched_at IS NULL OR dead_lettered_at IS NULL) AND ((dispatched_at IS NULL AND dead_lettered_at IS NULL) OR lease_token IS NULL)"
        );
        mapped.Check(
            "redrive_metadata",
            "(redrive_count = 0 AND last_redriven_at IS NULL) OR (redrive_count > 0 AND last_redriven_at IS NOT NULL)"
        );
        mapped.Index(
            "ix_pending",
            ["AvailableAt", "QueuedAt", "MessageId"],
            "dispatched_at IS NULL AND dead_lettered_at IS NULL",
            included: ["LeaseUntil", "RouteKey", "DispatchedAt", "DeadLetteredAt"]
        );
        mapped.Index(
            "ix_dead_letters",
            ["RouteKey", "DeadLetteredAt", "MessageId"],
            "dispatched_at IS NULL AND dead_lettered_at IS NOT NULL",
            included: ["DispatchedAt"]
        );
        mapped.Index(
            "ix_dispatched",
            ["RouteKey", "DispatchedAt", "MessageId"],
            "dispatched_at IS NOT NULL"
        );
        return model;
    }

    /// <summary>Maps one inbox table.</summary>
    /// <remarks>Its entity is named <c>Gloaming.Inbox:schema.name</c>.</remarks>
    /// <param name="model">The model of the context whose migrations own the table.</param>
    /// <param name="table">The inbox table.</param>
    /// <returns>The same model builder.</returns>
    /// <exception cref="ArgumentException">A name is longer than 128 UTF-16 code units, or the
    /// table's name starts with <c>#</c>.</exception>
    public static ModelBuilder ConfigureSqlServerInboxTable(
        this ModelBuilder model,
        StorageTable table
    )
    {
        var mapped = new MappedTable(model, "Inbox", table);
        mapped
            .Required<string>("SubscriptionKey", "subscription_key", KeyText)
            .UseCollation(KeyCollation);
        mapped.Required<string>("ProducerKey", "producer_key", KeyText).UseCollation(KeyCollation);
        mapped.Required<Guid>("MessageId", "message_id", "uniqueidentifier");
        mapped.Required<Guid>("ReceiptId", "receipt_id", "uniqueidentifier", "NEWID()");
        mapped.Required<string>("MessageName", "message_name", Text);
        mapped.Required<int>("SchemaVersion", "schema_version", "int");
        mapped.Required<string>("Payload", "payload", Text);
        mapped.Optional<string>("TenantKey", "tenant_key", Text);
        mapped.Optional<string>("CorrelationId", "correlation_id", Text);
        mapped.Optional<string>("CausationId", "causation_id", Text);
        mapped.Optional<string>("TraceParent", "trace_parent", Text);
        mapped.Optional<string>("TraceState", "trace_state", Text);
        mapped.Required<DateTimeOffset>("ReceivedAt", "received_at", Time, Clock);
        mapped.Required<DateTimeOffset>("AvailableAt", "available_at", Time, Clock);
        mapped.Optional<DateTimeOffset?>("ProcessedAt", "processed_at", Time);
        mapped.Required<long>("Revision", "revision", "bigint", "0");
        mapped.Required<long>("FailureCount", "failure_count", "bigint", "0");
        mapped.Required<long>("FailuresSinceRedrive", "failures_since_redrive", "bigint", "0");
        mapped.Optional<DateTimeOffset?>("LastFailedAt", "last_failed_at", Time);
        mapped
            .Optional<string>("LastFailureCode", "last_failure_code", "nvarchar(128)")
            .UseCollation(KeyCollation);
        mapped.Optional<DateTimeOffset?>("DeadLetteredAt", "dead_lettered_at", Time);
        mapped.Required<long>("RedriveCount", "redrive_count", "bigint", "0");
        mapped.Optional<DateTimeOffset?>("LastRedrivenAt", "last_redriven_at", Time);

        mapped.NonclusteredKey("SubscriptionKey", "ProducerKey", "MessageId");
        mapped.Check("receipt", "receipt_id <> '00000000-0000-0000-0000-000000000000'");
        mapped.Check("payload", "ISJSON(payload, VALUE) = 1");
        mapped.Check("schema", "schema_version > 0");
        mapped.Check(
            "failure_metadata",
            "(failure_count = 0 AND last_failed_at IS NULL AND last_failure_code IS NULL AND dead_lettered_at IS NULL) OR (failure_count > 0 AND last_failed_at IS NOT NULL AND last_failure_code IS NOT NULL AND LEN(last_failure_code) > 0)"
        );
        mapped.Check(
            "recovery_counts",
            "revision >= 0 AND failure_count >= 0 AND failures_since_redrive >= 0 AND failures_since_redrive <= failure_count AND redrive_count >= 0"
        );
        mapped.Check("recovery_state", "processed_at IS NULL OR dead_lettered_at IS NULL");
        mapped.Check(
            "redrive_metadata",
            "(redrive_count = 0 AND last_redriven_at IS NULL) OR (redrive_count > 0 AND last_redriven_at IS NOT NULL)"
        );
        mapped.UniqueClusteredIndex("ix_received", ["ReceivedAt", "ReceiptId"]);
        mapped.Index(
            "ix_pending",
            ["SubscriptionKey", "AvailableAt", "ReceivedAt", "ProducerKey", "MessageId"],
            "processed_at IS NULL AND dead_lettered_at IS NULL",
            included: ["ProcessedAt", "DeadLetteredAt"]
        );
        mapped.Index(
            "ix_dead_letters",
            ["SubscriptionKey", "ProducerKey", "DeadLetteredAt", "MessageId"],
            "processed_at IS NULL AND dead_lettered_at IS NOT NULL",
            included: ["ProcessedAt"]
        );
        mapped.Index(
            "ix_processed",
            ["SubscriptionKey", "ProducerKey", "ProcessedAt", "MessageId"],
            "processed_at IS NOT NULL AND dead_lettered_at IS NULL"
        );
        return model;
    }

    /// <summary>Maps one due-intent table.</summary>
    /// <remarks>Its entity is named <c>Gloaming.DueIntent:schema.name</c>.</remarks>
    /// <param name="model">The model of the context whose migrations own the table.</param>
    /// <param name="table">The due-intent table.</param>
    /// <returns>The same model builder.</returns>
    /// <exception cref="ArgumentException">A name is longer than 128 UTF-16 code units, or the
    /// table's name starts with <c>#</c>.</exception>
    public static ModelBuilder ConfigureSqlServerDueIntentTable(
        this ModelBuilder model,
        StorageTable table
    )
    {
        var mapped = new MappedTable(model, "DueIntent", table);
        mapped.Required<string>("ScopeKey", "scope_key", KeyText).UseCollation(KeyCollation);
        mapped.Required<Guid>("ScheduleId", "schedule_id", "uniqueidentifier");
        mapped.Required<Guid>("OccurrenceId", "occurrence_id", "uniqueidentifier");
        mapped.Required<DateTimeOffset>("DueAt", "due_at", Time);
        mapped.Required<int>("State", "state", "int");
        mapped.Optional<DateTimeOffset?>("ClosedAt", "closed_at", Time);
        mapped.Required<Guid>("MessageId", "message_id", "uniqueidentifier");
        mapped.Required<string>("RouteKey", "route_key", KeyText).UseCollation(KeyCollation);
        mapped.Required<string>("MessageName", "message_name", Text);
        mapped.Required<int>("SchemaVersion", "schema_version", "int");
        mapped.Required<string>("Payload", "payload", Text);
        mapped.Optional<string>("TenantKey", "tenant_key", Text);
        mapped.Optional<string>("CorrelationId", "correlation_id", Text);
        mapped.Optional<string>("CausationId", "causation_id", Text);
        mapped.Optional<string>("TraceParent", "trace_parent", Text);
        mapped.Optional<string>("TraceState", "trace_state", Text);

        mapped.Key("ScopeKey", "ScheduleId", "OccurrenceId");
        mapped.Check(
            "closed",
            "(state = 1 AND closed_at IS NULL) OR (state <> 1 AND closed_at IS NOT NULL)"
        );
        mapped.Check("payload", "ISJSON(payload, VALUE) = 1");
        mapped.Check("schema", "schema_version > 0");
        mapped.Check("state", "state IN (1, 2, 3)");
        mapped.UniqueIndex("ix_message", "MessageId");
        mapped.Index(
            "ix_pending",
            ["ScopeKey", "DueAt", "ScheduleId", "OccurrenceId"],
            "state = 1"
        );
        mapped.Index(
            "ix_closed",
            ["ScopeKey", "ClosedAt", "ScheduleId", "OccurrenceId"],
            "closed_at IS NOT NULL"
        );
        return model;
    }

    /// <summary>Maps one pair of contribution tables.</summary>
    /// <remarks>Their entities are named <c>Gloaming.ContributionSet:schema.name</c> and
    /// <c>Gloaming.Contribution:schema.name</c>.</remarks>
    /// <param name="model">The model of the context whose migrations own the tables.</param>
    /// <param name="sets">The set table.</param>
    /// <param name="contributions">The contribution table, which references the set table.</param>
    /// <returns>The same model builder.</returns>
    /// <exception cref="ArgumentException">A name is longer than 128 UTF-16 code units, or a table's
    /// name starts with <c>#</c>.</exception>
    public static ModelBuilder ConfigureSqlServerContributionTables(
        this ModelBuilder model,
        StorageTable sets,
        StorageTable contributions
    )
    {
        var set = new MappedTable(model, "ContributionSet", sets);
        set.Required<string>("ScopeKey", "scope_key", KeyText).UseCollation(KeyCollation);
        set.Required<Guid>("WorkId", "work_id", "uniqueidentifier");
        set.Required<Guid>("GenerationId", "generation_id", "uniqueidentifier");
        set.Required<string>("Expected", "expected", Text);
        set.Required<string>("Completion", "completion", Text);
        set.Optional<DateTimeOffset?>("DueAt", "due_at", Time);
        set.Optional<string>("TimeoutSignal", "timeout_signal", Text);
        set.Optional<string>("TimeoutOutcome", "timeout_outcome", Text);
        set.Required<int>("State", "state", "int");
        set.Optional<DateTimeOffset?>("ClosedAt", "closed_at", Time);

        set.Key("ScopeKey", "WorkId", "GenerationId");
        set.Check(
            "json",
            "ISJSON(expected, VALUE) = 1 AND ISJSON(completion, VALUE) = 1 AND (timeout_signal IS NULL OR ISJSON(timeout_signal, VALUE) = 1) AND (timeout_outcome IS NULL OR ISJSON(timeout_outcome, VALUE) = 1)"
        );
        set.Check("state", "state IN (1, 2, 3)");
        set.Check(
            "timeout",
            "(due_at IS NULL AND timeout_signal IS NULL AND timeout_outcome IS NULL) OR (due_at IS NOT NULL AND timeout_signal IS NOT NULL AND timeout_outcome IS NOT NULL)"
        );

        var contribution = new MappedTable(model, "Contribution", contributions);
        contribution.Required<string>("ScopeKey", "scope_key", KeyText).UseCollation(KeyCollation);
        contribution.Required<Guid>("WorkId", "work_id", "uniqueidentifier");
        contribution.Required<Guid>("GenerationId", "generation_id", "uniqueidentifier");
        contribution
            .Required<string>("ContributorId", "contributor_id", KeyText)
            .UseCollation(KeyCollation);
        contribution.Required<string>("Name", "name", Text);
        contribution.Required<int>("SchemaVersion", "schema_version", "int");
        contribution.Required<string>("Payload", "payload", Text);

        contribution.NonclusteredKey("ScopeKey", "WorkId", "GenerationId", "ContributorId");
        contribution.Check("payload", "ISJSON(payload, VALUE) = 1");
        contribution.Check("schema", "schema_version > 0");
        contribution.ClusteredIndex("ix_set", "ScopeKey", "WorkId", "GenerationId");
        contribution.References("set", set, "ScopeKey", "WorkId", "GenerationId");
        return model;
    }

    /// <summary>Maps one recurring-generation table.</summary>
    /// <remarks>Its entity is named <c>Gloaming.RecurringIntent:schema.name</c>.</remarks>
    /// <param name="model">The model of the context whose migrations own the table.</param>
    /// <param name="table">The recurring-generation table.</param>
    /// <returns>The same model builder.</returns>
    /// <exception cref="ArgumentException">A name is longer than 128 UTF-16 code units, or the
    /// table's name starts with <c>#</c>.</exception>
    public static ModelBuilder ConfigureSqlServerRecurringIntentTable(
        this ModelBuilder model,
        StorageTable table
    )
    {
        var mapped = new MappedTable(model, "RecurringIntent", table);
        mapped.Required<string>("ScopeKey", "scope_key", KeyText).UseCollation(KeyCollation);
        mapped.Required<Guid>("ScheduleId", "schedule_id", "uniqueidentifier");
        mapped.Required<Guid>("GenerationId", "generation_id", "uniqueidentifier");
        mapped.Required<string>("Definition", "definition", Text);
        mapped.Required<string>("Progress", "progress", Text);
        mapped.Required<int>("State", "state", "int");
        mapped.Optional<DateTimeOffset?>("StoppedAt", "stopped_at", Time);

        mapped.Key("ScopeKey", "ScheduleId", "GenerationId");
        mapped.Check("json", "ISJSON(definition, VALUE) = 1 AND ISJSON(progress, VALUE) = 1");
        mapped.Check("state", "state IN (1, 2, 3)");
        return model;
    }

    /// <summary>Maps one workflow table.</summary>
    /// <remarks>Its entity is named <c>Gloaming.Workflow:schema.name</c>.</remarks>
    /// <param name="model">The model of the context whose migrations own the table.</param>
    /// <param name="table">The workflow table.</param>
    /// <returns>The same model builder.</returns>
    /// <exception cref="ArgumentException">A name is longer than 128 UTF-16 code units, or the
    /// table's name starts with <c>#</c>.</exception>
    public static ModelBuilder ConfigureSqlServerWorkflowTable(
        this ModelBuilder model,
        StorageTable table
    )
    {
        var mapped = new MappedTable(model, "Workflow", table);
        mapped
            .Required<string>("WorkflowType", "workflow_type", KeyText)
            .UseCollation(KeyCollation);
        mapped.Required<Guid>("Id", "id", "uniqueidentifier");
        mapped.Optional<string>("TenantKey", "tenant_key", KeyText).UseCollation(KeyCollation);
        mapped.Required<int>("DefinitionVersion", "definition_version", "int");
        mapped.Required<long>("Version", "version", "bigint");
        mapped.Required<int>("Status", "status", "int");
        mapped.Optional<string>("ContinuationName", "continuation_name", Text);
        mapped.Optional<Guid?>("PendingCommandId", "pending_command_id", "uniqueidentifier");
        mapped.Required<string>("InitialInput", "initial_input", Text);
        mapped.Required<string>("State", "state", Text);
        mapped.Required<string>("Operations", "operations", Text);
        mapped.Optional<DateTimeOffset?>("CompletedAt", "completed_at", Time);

        mapped.Key("WorkflowType", "Id");
        mapped.Check("versions", "definition_version > 0 AND version > 0");
        mapped.Check(
            "json",
            "ISJSON(initial_input, VALUE) = 1 AND ISJSON(state, VALUE) = 1 AND ISJSON(operations, VALUE) = 1"
        );
        mapped.Check(
            "continuation",
            "(status = 2 AND continuation_name IS NULL) OR (status IN (1, 3) AND continuation_name IS NOT NULL)"
        );
        mapped.Check(
            "pending_command",
            "(status = 1 AND pending_command_id IS NOT NULL) OR (status <> 1 AND pending_command_id IS NULL)"
        );
        return model;
    }
}
