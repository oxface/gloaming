using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.TestSupport;

// Read-only views of the provided outbox, inbox and due-intent rows, so proofs can assert stored state with
// LINQ. Storage creates the tables from its DDL; these mappings are excluded from migrations and
// never written through EF.
public sealed class OutboxRow
{
    public Guid MessageId { get; private set; }
    public string RouteKey { get; private set; } = null!;
    public string MessageName { get; private set; } = null!;
    public int SchemaVersion { get; private set; }
    public JsonElement Payload { get; private set; }
    public string? TenantKey { get; private set; }
    public string? CorrelationId { get; private set; }
    public string? CausationId { get; private set; }
    public string? TraceParent { get; private set; }
    public string? TraceState { get; private set; }
    public DateTimeOffset QueuedAt { get; private set; }
    public DateTimeOffset AvailableAt { get; private set; }
    public DateTimeOffset? DispatchedAt { get; private set; }
    public Guid? LeaseToken { get; private set; }
    public DateTimeOffset? LeaseUntil { get; private set; }
    public long Attempts { get; private set; }
    public long Revision { get; private set; }
    public long FailureCount { get; private set; }
    public long FailuresSinceRedrive { get; private set; }
    public DateTimeOffset? LastFailedAt { get; private set; }
    public string? LastFailureCode { get; private set; }
    public DateTimeOffset? DeadLetteredAt { get; private set; }
    public long RedriveCount { get; private set; }
    public DateTimeOffset? LastRedrivenAt { get; private set; }
}

public sealed class InboxRow
{
    public string SubscriptionKey { get; private set; } = null!;
    public string ProducerKey { get; private set; } = null!;
    public Guid MessageId { get; private set; }
    public Guid ReceiptId { get; private set; }
    public string MessageName { get; private set; } = null!;
    public int SchemaVersion { get; private set; }
    public JsonElement Payload { get; private set; }
    public string? TenantKey { get; private set; }
    public string? CorrelationId { get; private set; }
    public string? CausationId { get; private set; }
    public string? TraceParent { get; private set; }
    public string? TraceState { get; private set; }
    public DateTimeOffset ReceivedAt { get; private set; }
    public DateTimeOffset AvailableAt { get; private set; }
    public DateTimeOffset? ProcessedAt { get; private set; }
    public long Revision { get; private set; }
    public long FailureCount { get; private set; }
    public long FailuresSinceRedrive { get; private set; }
    public DateTimeOffset? LastFailedAt { get; private set; }
    public string? LastFailureCode { get; private set; }
    public DateTimeOffset? DeadLetteredAt { get; private set; }
    public long RedriveCount { get; private set; }
    public DateTimeOffset? LastRedrivenAt { get; private set; }
}

public sealed class DueIntentRow
{
    public string ScopeKey { get; private set; } = null!;
    public Guid ScheduleId { get; private set; }
    public Guid OccurrenceId { get; private set; }
    public DateTimeOffset DueAt { get; private set; }
    public DueIntentState State { get; private set; }
    public DateTimeOffset? ClosedAt { get; private set; }
    public Guid MessageId { get; private set; }
    public string RouteKey { get; private set; } = null!;
    public string MessageName { get; private set; } = null!;
    public int SchemaVersion { get; private set; }
    public string Payload { get; private set; } = null!;
    public string? TenantKey { get; private set; }
}

public static class MessagingRows
{
    public static ModelBuilder MapDueIntentRows(
        this ModelBuilder model,
        string schema,
        string table
    )
    {
        var row = model.Entity<DueIntentRow>();
        row.ToTable(table, schema, mapping => mapping.ExcludeFromMigrations());
        row.HasKey(item => new
        {
            item.ScopeKey,
            item.ScheduleId,
            item.OccurrenceId,
        });
        row.Property(item => item.ScopeKey).HasColumnName("scope_key");
        row.Property(item => item.ScheduleId).HasColumnName("schedule_id");
        row.Property(item => item.OccurrenceId).HasColumnName("occurrence_id");
        row.Property(item => item.DueAt).HasColumnName("due_at");
        row.Property(item => item.State).HasColumnName("state");
        row.Property(item => item.ClosedAt).HasColumnName("closed_at");
        row.Property(item => item.MessageId).HasColumnName("message_id");
        row.Property(item => item.RouteKey).HasColumnName("route_key");
        row.Property(item => item.MessageName).HasColumnName("message_name");
        row.Property(item => item.SchemaVersion).HasColumnName("schema_version");
        row.Property(item => item.Payload).HasColumnName("payload").HasColumnType("jsonb");
        row.Property(item => item.TenantKey).HasColumnName("tenant_key");
        return model;
    }

    public static ModelBuilder MapOutboxRows(this ModelBuilder model, string schema, string table)
    {
        var row = model.Entity<OutboxRow>();
        row.ToTable(table, schema, mapping => mapping.ExcludeFromMigrations());
        row.HasKey(item => item.MessageId);
        row.Property(item => item.MessageId).HasColumnName("message_id");
        row.Property(item => item.RouteKey).HasColumnName("route_key");
        row.Property(item => item.MessageName).HasColumnName("message_name");
        row.Property(item => item.SchemaVersion).HasColumnName("schema_version");
        row.Property(item => item.Payload).HasColumnName("payload").HasColumnType("jsonb");
        row.Property(item => item.TenantKey).HasColumnName("tenant_key");
        row.Property(item => item.CorrelationId).HasColumnName("correlation_id");
        row.Property(item => item.CausationId).HasColumnName("causation_id");
        row.Property(item => item.TraceParent).HasColumnName("trace_parent");
        row.Property(item => item.TraceState).HasColumnName("trace_state");
        row.Property(item => item.QueuedAt).HasColumnName("queued_at");
        row.Property(item => item.AvailableAt).HasColumnName("available_at");
        row.Property(item => item.DispatchedAt).HasColumnName("dispatched_at");
        row.Property(item => item.LeaseToken).HasColumnName("lease_token");
        row.Property(item => item.LeaseUntil).HasColumnName("lease_until");
        row.Property(item => item.Attempts).HasColumnName("attempts");
        row.Property(item => item.Revision).HasColumnName("revision");
        row.Property(item => item.FailureCount).HasColumnName("failure_count");
        row.Property(item => item.FailuresSinceRedrive).HasColumnName("failures_since_redrive");
        row.Property(item => item.LastFailedAt).HasColumnName("last_failed_at");
        row.Property(item => item.LastFailureCode).HasColumnName("last_failure_code");
        row.Property(item => item.DeadLetteredAt).HasColumnName("dead_lettered_at");
        row.Property(item => item.RedriveCount).HasColumnName("redrive_count");
        row.Property(item => item.LastRedrivenAt).HasColumnName("last_redriven_at");
        return model;
    }

    public static ModelBuilder MapInboxRows(this ModelBuilder model, string schema, string table)
    {
        var row = model.Entity<InboxRow>();
        row.ToTable(table, schema, mapping => mapping.ExcludeFromMigrations());
        row.HasKey(item => new
        {
            item.SubscriptionKey,
            item.ProducerKey,
            item.MessageId,
        });
        row.Property(item => item.SubscriptionKey).HasColumnName("subscription_key");
        row.Property(item => item.ProducerKey).HasColumnName("producer_key");
        row.Property(item => item.MessageId).HasColumnName("message_id");
        row.Property(item => item.ReceiptId).HasColumnName("receipt_id");
        row.Property(item => item.MessageName).HasColumnName("message_name");
        row.Property(item => item.SchemaVersion).HasColumnName("schema_version");
        row.Property(item => item.Payload).HasColumnName("payload").HasColumnType("jsonb");
        row.Property(item => item.TenantKey).HasColumnName("tenant_key");
        row.Property(item => item.CorrelationId).HasColumnName("correlation_id");
        row.Property(item => item.CausationId).HasColumnName("causation_id");
        row.Property(item => item.TraceParent).HasColumnName("trace_parent");
        row.Property(item => item.TraceState).HasColumnName("trace_state");
        row.Property(item => item.ReceivedAt).HasColumnName("received_at");
        row.Property(item => item.AvailableAt).HasColumnName("available_at");
        row.Property(item => item.ProcessedAt).HasColumnName("processed_at");
        row.Property(item => item.Revision).HasColumnName("revision");
        row.Property(item => item.FailureCount).HasColumnName("failure_count");
        row.Property(item => item.FailuresSinceRedrive).HasColumnName("failures_since_redrive");
        row.Property(item => item.LastFailedAt).HasColumnName("last_failed_at");
        row.Property(item => item.LastFailureCode).HasColumnName("last_failure_code");
        row.Property(item => item.DeadLetteredAt).HasColumnName("dead_lettered_at");
        row.Property(item => item.RedriveCount).HasColumnName("redrive_count");
        row.Property(item => item.LastRedrivenAt).HasColumnName("last_redriven_at");
        return model;
    }
}
