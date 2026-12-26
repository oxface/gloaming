using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.TestSupport;

// Read-only views of the provided outbox, inbox and due-intent rows, so proofs can assert stored state with
// LINQ. Storage creates the tables from its DDL; these mappings are excluded from migrations and
// never written through EF.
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
