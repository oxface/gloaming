using System.Text;
using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Gloaming.Auditing.EntityFrameworkCore;

/// <summary>Adds the audit record to a consumer's EF model.</summary>
/// <remarks>
/// The mapping is relational and the consumer can change it. It declares that the model's saves
/// require the audit save guard, which
/// <see cref="AuditServiceCollectionExtensions.AddAuditSaveGuard{TContext}"/> registers.
/// </remarks>
public static class AuditModelBuilderExtensions
{
    /// <summary>Maps the audit record to one table of the model.</summary>
    /// <remarks>
    /// Names every column in <c>snake_case</c> and sets no column type: give
    /// <see cref="AuditRecord.Details"/> the database's JSON type, or a value converter where the
    /// provider has no mapping for <see cref="System.Text.Json.JsonElement"/>. Row security and
    /// other ownership rules are the consumer's. The primary key is named <c>pk_</c> and the
    /// table's name, and the index <c>ix_</c>, the table's name and <c>_subject_timeline</c>.
    /// The mapping uses the supplied table name as given and checks the generated names
    /// before returning the builder. A later <c>ToTable</c> leaves those names unchanged.
    /// The mapping does not check later calls to <c>ToTable</c>, <c>HasName</c> or
    /// <c>HasDatabaseName</c>. Choosing shorter names later cannot prevent a refusal here.
    /// </remarks>
    /// <param name="model">The model of the context that stages the entries.</param>
    /// <param name="schema">The table's schema.</param>
    /// <param name="table">The table's name, by default <c>audit_entries</c>.</param>
    /// <returns>The record's entity builder, for further mapping.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="model"/>, <paramref name="schema"/> or <paramref name="table"/> is null.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="schema"/> or <paramref name="table"/> is blank, or the name of the index
    /// has more UTF-8 bytes than the provider's maximum identifier length.
    /// </exception>
    public static EntityTypeBuilder<AuditRecord> ConfigureAudit(
        this ModelBuilder model,
        string schema,
        string table = "audit_entries"
    )
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);

        // EF passes a longer name on, and PostgreSQL would cut it to 63 bytes.
        string index = $"ix_{table}_subject_timeline";
        int limit = model.Model.GetMaxIdentifierLength();
        if (Encoding.UTF8.GetByteCount(index) > limit)
            throw new ArgumentException(
                $"Use a shorter table name: '{index}' exceeds the limit of {limit} bytes for a name.",
                nameof(table)
            );

        model.HasSaveCapability(
            AuditModelMetadata.CapabilityKey,
            nameof(AuditServiceCollectionExtensions.AddAuditSaveGuard)
        );
        var row = model.Entity<AuditRecord>();
        row.ToTable(table, schema);
        row.HasAnnotation(AuditModelMetadata.EntityAnnotation, true);
        row.HasKey(item => item.Id).HasName($"pk_{table}");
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
            .HasDatabaseName(index);
        return row;
    }
}
