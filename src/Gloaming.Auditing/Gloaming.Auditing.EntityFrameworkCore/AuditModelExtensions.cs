using Gloaming.EntityFrameworkCore;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Gloaming.Auditing.EntityFrameworkCore;

/// <summary>Editable native relational mapping of the audit record; <see cref="AuditCapabilityRegistration.AddAuditValidation{TContext}"/> registers its save guard.</summary>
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

        model.RequireGloamingCapability(
            AuditModelMetadata.CapabilityKey,
            nameof(AuditCapabilityRegistration.AddAuditValidation)
        );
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

    // The registered capability's guard. It reads tracked state only, and doesn't cover raw SQL, bulk
    // writes or omitted staging.
    internal static void ValidateAuditChanges(this DbContext database)
    {
        ArgumentNullException.ThrowIfNull(database);

        foreach (var tracked in database.ChangeTracker.Entries<AuditRecord>())
        {
            if (tracked.State is EntityState.Modified or EntityState.Deleted)
                throw new InvalidOperationException(
                    "Tracked audit records cannot be edited or deleted."
                );

            // An attempt that failed or rolled back leaves its audit added. A retry, or a later save
            // of the same context, would otherwise store it without the change it describes.
            if (
                tracked.State == EntityState.Added
                && tracked.Entity.StagingTransaction is { } staging
                && !ReferenceEquals(
                    staging,
                    ParticipationTransactions.Current(database, ParticipationTransaction.Pinned)
                )
            )
                throw new InvalidOperationException(
                    "Save audits in the active native transaction that staged them."
                );
        }
    }
}
