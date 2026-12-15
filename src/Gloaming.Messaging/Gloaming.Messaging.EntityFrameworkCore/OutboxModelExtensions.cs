using Gloaming.EntityFrameworkCore;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Gloaming.Messaging.EntityFrameworkCore;

/// <summary>Explicit relational mapping and tracked-save validation for the provided outbox record.</summary>
public static class OutboxModelExtensions
{
    internal const string Capability = "outbox";
    internal const string Annotation = "Gloaming:Outbox";
    private const string ParticipantName = "outbox";

    /// <summary>Registers one provided outbox record in this context at the supplied schema and table.</summary>
    /// <remarks>Provider-specific payload and database-time configuration is still required.</remarks>
    public static EntityTypeBuilder<OutboxMessageRecord> ConfigureOutbox(
        this ModelBuilder model,
        string schema,
        string table
    )
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);

        model.RequireGloamingCapability(
            Capability,
            nameof(OutboxCapabilityRegistration.AddOutboxValidation)
        );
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

    /// <summary>
    /// Validates tracked outbox writes before a synchronous native save. Does not guard raw SQL or bulk
    /// writes.
    /// </summary>
    /// <remarks>
    /// Rejects edits and deletes, and records enqueued in this context lease that are still to be
    /// inserted unless the save runs in the active native transaction that enqueued them. An added
    /// record must keep its envelope and leave its database-managed lifecycle unassigned. While that
    /// transaction is current, a record EF already reports as saved must still match its stored key
    /// and generated columns, so premature acceptance or an insert a savepoint rollback undid
    /// rejects the save. Call <see cref="ValidateOutboxChangesAsync"/> from the asynchronous save
    /// override.
    /// </remarks>
    /// <param name="database">The saving context.</param>
    /// <exception cref="InvalidOperationException">The save is rejected.</exception>
    public static void ValidateOutboxChanges(this DbContext database)
    {
        ArgumentNullException.ThrowIfNull(database);

        StoredParticipants.Verify(ParticipantName, ValidateTrackedOutbox(database));
    }

    /// <summary>
    /// Validates tracked outbox writes before an asynchronous native save, as
    /// <see cref="ValidateOutboxChanges"/> does, with cancellable native asynchronous reads.
    /// </summary>
    /// <param name="database">The saving context.</param>
    /// <param name="cancellationToken">Cancels the stored reads.</param>
    /// <returns>A task that completes when the save is accepted.</returns>
    /// <exception cref="InvalidOperationException">The save is rejected.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public static async Task ValidateOutboxChangesAsync(
        this DbContext database,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(database);
        cancellationToken.ThrowIfCancellationRequested();

        await StoredParticipants.VerifyAsync(
            ParticipantName,
            ValidateTrackedOutbox(database),
            cancellationToken
        );
    }

    // Returns the Unchanged enqueued records, whose stored rows the narrow shared read verifies.
    private static List<StoredParticipant> ValidateTrackedOutbox(DbContext database)
    {
        List<StoredParticipant> unchanged = [];
        database.ChangeTracker.DetectChanges();
        foreach (var entry in database.ChangeTracker.Entries<OutboxMessageRecord>())
        {
            if (entry.State is EntityState.Modified or EntityState.Deleted)
                throw new InvalidOperationException(
                    "Tracked outbox envelopes and lifecycle cannot be edited or deleted."
                );

            var row = entry.Entity;
            var registration = OutboxEnqueueRegistry.Find(database, row);
            var transaction = database.Database.CurrentTransaction;

            // A row this lease loaded rather than enqueued, or one whose enqueuing EF transaction is
            // no longer current, is not verified: after commit the dispatcher may advance its stored
            // lifecycle.
            if (
                entry.State == EntityState.Unchanged
                && (registration is null || !ReferenceEquals(registration.Transaction, transaction))
            )
                continue;

            if (
                registration is null
                || ParticipationTransactions.Current(database, ParticipationTransaction.Pinned)
                    is not { } active
                || !ReferenceEquals(registration.Transaction, active)
            )
                throw new InvalidOperationException(
                    "Save outgoing work in the native transaction that enqueued it."
                );

            // EF acceptance does not establish that the insert survived in the transaction. The
            // producer may lack payload SELECT, so the read selects only the key and the values the
            // insert returned.
            if (entry.State == EntityState.Unchanged)
            {
                unchanged.Add(new(entry, Read: StoredRead.KeyAndGenerated));
                continue;
            }

            var message = registration.Message;
            if (
                row.MessageId != message.MessageId
                || row.RouteKey != message.RouteKey
                || row.MessageName != message.MessageName
                || row.SchemaVersion != message.SchemaVersion
                || row.TenantKey != message.TenantKey
                || row.CorrelationId != message.CorrelationId
                || row.CausationId != message.CausationId
                || row.TraceParent != message.TraceParent
                || row.TraceState != message.TraceState
                || row.Payload.ValueKind == System.Text.Json.JsonValueKind.Undefined
                || row.Payload.GetRawText() != message.Payload.GetRawText()
                || row.QueuedAt != default
                || row.AvailableAt != default
                || row.DispatchedAt is not null
                || row.LeaseToken is not null
                || row.LeaseUntil is not null
                || row.Attempts != 0
                || row.Revision != 0
                || row.FailureCount != 0
                || row.FailuresSinceRedrive != 0
                || row.LastFailedAt is not null
                || row.LastFailureCode is not null
                || row.DeadLetteredAt is not null
                || row.RedriveCount != 0
                || row.LastRedrivenAt is not null
            )
                throw new InvalidOperationException(
                    "Do not change the enqueued envelope or assign its database-managed lifecycle."
                );
        }

        return unchanged;
    }
}
