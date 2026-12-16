using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Gloaming.Messaging.EntityFrameworkCore;

/// <summary>Explicit relational mapping for the provided outbox record.</summary>
public static class OutboxModelExtensions
{
    internal const string Annotation = "Gloaming:Outbox";

    /// <summary>Registers one provided outbox record in this context at the supplied schema and table.</summary>
    /// <remarks>Provider-specific payload and database-time configuration is still required. The mapping
    /// lets migrations create the table and lets the dispatcher name it; enqueue inserts rows with SQL, and
    /// tracked writes of the record are not supported.</remarks>
    /// <param name="model">The context's model builder.</param>
    /// <param name="schema">The table's schema.</param>
    /// <param name="table">The table's name.</param>
    /// <returns>The record's entity builder.</returns>
    public static EntityTypeBuilder<OutboxMessageRecord> ConfigureOutbox(
        this ModelBuilder model,
        string schema,
        string table
    )
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);

        var row = model.Entity<OutboxMessageRecord>();
        row.ToTable(table, schema);
        row.HasAnnotation(Annotation, true);
        row.HasKey(item => item.MessageId);
        row.Property(item => item.MessageId).HasColumnName("message_id").ValueGeneratedNever();
        row.Property(item => item.RouteKey).HasColumnName("destination");
        row.Property(item => item.MessageName).HasColumnName("message_name");
        row.Property(item => item.SchemaVersion).HasColumnName("schema_version");
        row.Property(item => item.Payload).HasColumnName("payload");
        row.Property(item => item.TenantKey).HasColumnName("tenant_key");
        row.Property(item => item.CorrelationId).HasColumnName("correlation_id");
        row.Property(item => item.CausationId).HasColumnName("causation_id");
        row.Property(item => item.TraceParent).HasColumnName("trace_parent");
        row.Property(item => item.TraceState).HasColumnName("trace_state");
        row.Property(item => item.QueuedAt).HasColumnName("queued_at").ValueGeneratedOnAdd();
        row.Property(item => item.AvailableAt).HasColumnName("available_at").ValueGeneratedOnAdd();
        row.Property(item => item.DispatchedAt).HasColumnName("dispatched_at");
        row.Property(item => item.LeaseToken).HasColumnName("lease_token");
        row.Property(item => item.LeaseUntil).HasColumnName("lease_until");
        row.Property(item => item.Attempts).HasColumnName("attempts");
        row.Property(item => item.Revision).HasColumnName("revision").HasDefaultValue(0L);
        row.Property(item => item.FailureCount).HasColumnName("failure_count").HasDefaultValue(0L);
        row.Property(item => item.FailuresSinceRedrive)
            .HasColumnName("failures_since_redrive")
            .HasDefaultValue(0L);
        row.Property(item => item.LastFailedAt).HasColumnName("last_failed_at");
        row.Property(item => item.LastFailureCode)
            .HasColumnName("last_failure_code")
            .HasMaxLength(128);
        row.Property(item => item.DeadLetteredAt).HasColumnName("dead_lettered_at");
        row.Property(item => item.RedriveCount).HasColumnName("redrive_count").HasDefaultValue(0L);
        row.Property(item => item.LastRedrivenAt).HasColumnName("last_redriven_at");
        row.HasIndex(item => new
        {
            item.AvailableAt,
            item.LeaseUntil,
            item.MessageId,
        });
        return row;
    }
}
