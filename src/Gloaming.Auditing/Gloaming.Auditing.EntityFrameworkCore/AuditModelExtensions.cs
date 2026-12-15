using Gloaming.EntityFrameworkCore;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Gloaming.Auditing.EntityFrameworkCore;

/// <summary>Editable native relational mapping and explicit validation of tracked audit writes.</summary>
public static class AuditModelExtensions
{
    private const string ParticipantName = "audit";
    private const string NpgsqlProvider = "Npgsql.EntityFrameworkCore.PostgreSQL";

    // Comparison overrides for the stored reads; see Timestamp.
    private static readonly PropertyComparison StoredTime = (_, stored, tracked) =>
        Timestamp(stored, tracked, useNpgsqlTimestampPrecision: false);

    private static readonly PropertyComparison NpgsqlStoredTime = (_, stored, tracked) =>
        Timestamp(stored, tracked, useNpgsqlTimestampPrecision: true);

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

    /// <summary>Validates tracked audit participation before a synchronous native save.</summary>
    /// <remarks>
    /// Does not guard raw SQL, bulk writes or omitted staging. A saved audit is verified only while
    /// the EF transaction that staged it is current; a save after that transaction is no longer
    /// current neither reads nor rejects it.
    /// </remarks>
    public static void ValidateAuditChanges(this DbContext database)
    {
        ArgumentNullException.ThrowIfNull(database);

        StoredParticipants.Verify(ParticipantName, ValidateTrackedAudits(database));
    }

    /// <summary>Validates tracked audit participation before an asynchronous native save.</summary>
    /// <remarks>
    /// Does not guard raw SQL, bulk writes or omitted staging. A saved audit is verified only while
    /// the EF transaction that staged it is current; a save after that transaction is no longer
    /// current neither reads nor rejects it.
    /// </remarks>
    public static async Task ValidateAuditChangesAsync(
        this DbContext database,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(database);
        cancellationToken.ThrowIfCancellationRequested();

        await StoredParticipants.VerifyAsync(
            ParticipantName,
            ValidateTrackedAudits(database),
            cancellationToken
        );
    }

    // Returns the Unchanged staged audits, whose stored rows the shared reads verify.
    private static List<StoredParticipant> ValidateTrackedAudits(DbContext database)
    {
        List<StoredParticipant> unchanged = [];
        bool npgsql = database.Database.ProviderName == NpgsqlProvider;
        database.ChangeTracker.DetectChanges();
        foreach (var tracked in database.ChangeTracker.Entries<AuditRecord>())
        {
            if (tracked.State is EntityState.Modified or EntityState.Deleted)
                throw new InvalidOperationException(
                    "Tracked audit records cannot be edited or deleted."
                );

            var registration = AuditStageRegistry.Find(tracked.Entity);

            // A row this lease loaded rather than staged, or a saved one whose staging EF
            // transaction is no longer current, is not verified, as the outbox guard does.
            if (
                tracked.State == EntityState.Unchanged
                && (
                    registration is null
                    || !ReferenceEquals(
                        registration.Transaction,
                        database.Database.CurrentTransaction
                    )
                )
            )
                continue;

            if (
                registration is null
                || registration.ContextId != database.ContextId
                || ParticipationTransactions.Current(database, ParticipationTransaction.Pinned)
                    is not { } active
                || !ReferenceEquals(registration.Transaction, active)
            )
                throw new InvalidOperationException(
                    "Save audits in the active native transaction that staged them."
                );

            bool accepted = tracked.State == EntityState.Unchanged;
            bool matches = accepted
                ? tracked.Entity.MatchesStored(registration.Entry, npgsql)
                : tracked.Entity.MatchesPending(registration.Entry);
            if (!matches)
                throw new InvalidOperationException("Do not change a staged audit envelope.");

            // EF acceptance does not establish that the insert survived in the transaction.
            if (accepted)
                unchanged.Add(new(tracked, npgsql ? NpgsqlStoredTime : StoredTime));
        }

        return unchanged;
    }

    // Every stored timestamp keeps instant equality, and under Npgsql it may be the tracked value
    // at PostgreSQL's microsecond precision. Other properties use the default comparison, which
    // already ignores the member order JSONB stores.
    private static bool? Timestamp(
        object? stored,
        object? tracked,
        bool useNpgsqlTimestampPrecision
    ) =>
        (stored, tracked) is (DateTimeOffset storedTime, DateTimeOffset trackedTime)
            ? AuditRecord.MatchesStoredTime(storedTime, trackedTime, useNpgsqlTimestampPrecision)
            : null;
}
