using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Auditing.EntityFrameworkCore;

/// <summary>Editable native relational mapping and explicit validation of tracked audit writes.</summary>
public static class AuditModelExtensions
{
    /// <summary>Maps one provided record per context; consumer supplies provider JSON mapping and ownership policy.</summary>
    public static EntityTypeBuilder<AuditRecord> ConfigureAudit(
        this ModelBuilder model,
        string schema,
        string table
    )
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);

        model.RequireGloamingCapability(AuditModelMetadata.CapabilityKey);
        var row = model.Entity<AuditRecord>();
        row.ToTable(table, schema);
        row.HasAnnotation(AuditModelMetadata.EntityAnnotation, true);
        row.HasKey(item => item.Id);
        row.Property(item => item.Id).ValueGeneratedNever();
        row.Property(item => item.Id).HasColumnName("id");
        row.Property(item => item.OccurredAt).HasColumnName("occurred_at");
        row.Property(item => item.ActorKind).HasColumnName("actor_kind");
        row.Property(item => item.ActorKey).HasColumnName("actor_key");
        row.Property(item => item.InitiatorKind).HasColumnName("initiator_kind");
        row.Property(item => item.InitiatorKey).HasColumnName("initiator_key");
        row.Property(item => item.Source).HasColumnName("source").IsRequired();
        row.Property(item => item.Action).HasColumnName("action").IsRequired();
        row.Property(item => item.SubjectType).HasColumnName("subject_type").IsRequired();
        row.Property(item => item.SubjectKey).HasColumnName("subject_key");
        row.Property(item => item.Outcome).HasColumnName("outcome").IsRequired();
        row.Property(item => item.SchemaVersion).HasColumnName("schema_version");
        row.Property(item => item.Details).HasColumnName("details");
        row.Property(item => item.ReasonCode).HasColumnName("reason_code");
        row.Property(item => item.TenantKey).HasColumnName("tenant_key");
        row.HasIndex(item => new
            {
                item.TenantKey,
                item.SubjectType,
                item.SubjectKey,
                item.OccurredAt,
                item.Id,
            })
            .HasDatabaseName("ix_audit_subject_timeline");
        return row;
    }

    /// <summary>Validates tracked audit participation before a synchronous native save.</summary>
    /// <remarks>Does not guard raw SQL, bulk writes or omitted staging.</remarks>
    public static void ValidateAuditChanges(this DbContext database)
    {
        ArgumentNullException.ThrowIfNull(database);

        foreach (var (tracked, staged) in ValidateTrackedAudits(database))
            RequireStoredAudit(tracked, tracked.GetDatabaseValues(), staged);
    }

    /// <summary>Validates tracked audit participation before an asynchronous native save.</summary>
    /// <remarks>Does not guard raw SQL, bulk writes or omitted staging.</remarks>
    public static async Task ValidateAuditChangesAsync(
        this DbContext database,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(database);
        cancellationToken.ThrowIfCancellationRequested();

        foreach (var (tracked, staged) in ValidateTrackedAudits(database))
            RequireStoredAudit(
                tracked,
                await tracked.GetDatabaseValuesAsync(cancellationToken),
                staged
            );
    }

    private static List<(
        EntityEntry<AuditRecord> Tracked,
        AuditEntry Staged
    )> ValidateTrackedAudits(DbContext database)
    {
        List<(EntityEntry<AuditRecord>, AuditEntry)>? unchanged = null;
        database.ChangeTracker.DetectChanges();
        foreach (var tracked in database.ChangeTracker.Entries<AuditRecord>())
        {
            if (tracked.State is EntityState.Modified or EntityState.Deleted)
                throw new InvalidOperationException(
                    "Tracked audit records cannot be edited or deleted."
                );

            var registration = AuditStageRegistry.Find(tracked.Entity);
            if (tracked.State == EntityState.Unchanged && registration is null)
                continue;

            var transaction = database.Database.CurrentTransaction;
            if (
                registration is null
                || registration.ContextId != database.ContextId
                || transaction is null
                || !ReferenceEquals(registration.Transaction, transaction)
                || transaction.GetDbTransaction().Connection is null
            )
                throw new InvalidOperationException(
                    "Save audits in the active native transaction that staged them."
                );

            bool accepted = tracked.State == EntityState.Unchanged;
            bool matches = accepted
                ? MatchesStoredRepresentation(tracked, tracked.Entity, registration.Entry)
                : tracked.Entity.MatchesPending(registration.Entry);
            if (!matches)
                throw new InvalidOperationException("Do not change a staged audit envelope.");

            // EF acceptance does not establish that the insert survived in the transaction.
            if (accepted)
                (unchanged ??= []).Add((tracked, registration.Entry));
        }

        return unchanged ?? [];
    }

    private static void RequireStoredAudit(
        EntityEntry<AuditRecord> tracked,
        PropertyValues? stored,
        AuditEntry staged
    )
    {
        if (
            stored?.ToObject() is not AuditRecord row
            || !MatchesStoredRepresentation(tracked, row, staged)
        )
            throw new InvalidOperationException(
                "An unchanged staged audit must match the stored envelope in its original transaction."
            );
    }

    private static bool MatchesStoredRepresentation(
        EntityEntry<AuditRecord> tracked,
        AuditRecord row,
        AuditEntry staged
    )
    {
        bool npgsql =
            tracked.Context.Database.ProviderName == "Npgsql.EntityFrameworkCore.PostgreSQL";
        bool jsonb =
            npgsql && tracked.Property(audit => audit.Details).Metadata.GetColumnType() == "jsonb";
        return row.MatchesStored(staged, useNpgsqlTimestampPrecision: npgsql, jsonb: jsonb);
    }
}
