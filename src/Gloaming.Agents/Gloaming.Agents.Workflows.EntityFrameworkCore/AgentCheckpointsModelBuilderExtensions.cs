using System.Text;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Gloaming.Agents.Workflows.EntityFrameworkCore;

/// <summary>Adds the workflow checkpoints to a consumer's EF model.</summary>
/// <remarks>
/// The mapping declares that the model's saves require the save guard for partitioned records,
/// which <c>AddPartitionedRecordsSaveGuard</c> of <c>Gloaming.EntityFrameworkCore</c>
/// registers.
/// </remarks>
public static class AgentCheckpointsModelBuilderExtensions
{
    /// <summary>Maps the checkpoints to one table of the consumer's schema.</summary>
    /// <remarks>
    /// Names every column in <c>snake_case</c>, the partition column <c>partition_key</c>. Maps
    /// key, session and parent-reference columns with a maximum length of 200 characters; EF's
    /// SQLite provider declares no length. The primary key is named <c>pk_</c> and the table's
    /// name, and the unique index <c>ix_</c>, the table's name and <c>_sequence</c>.
    /// The mapping uses the supplied table name as given and checks the generated names
    /// before returning the builder. A later <c>ToTable</c> leaves those names unchanged.
    /// The mapping does not check later calls to <c>ToTable</c>, <c>HasName</c> or
    /// <c>HasDatabaseName</c>. Choosing shorter names later cannot prevent a refusal here.
    /// </remarks>
    /// <param name="model">The model of the context that stores the checkpoints.</param>
    /// <param name="schema">The table's schema.</param>
    /// <param name="table">The table's name.</param>
    /// <returns>The checkpoint's entity builder, for further mapping.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="model"/>, <paramref name="schema"/> or <paramref name="table"/> is null.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="schema"/> or <paramref name="table"/> is blank, or the name of the index
    /// has more UTF-8 bytes than the provider's maximum identifier length.
    /// </exception>
    public static EntityTypeBuilder<AgentCheckpoint> ConfigureAgentCheckpoints(
        this ModelBuilder model,
        string schema,
        string table = "agent_checkpoints"
    )
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);

        // EF passes a longer name on, and PostgreSQL would cut it to 63 bytes.
        string index = $"ix_{table}_sequence";
        int limit = model.Model.GetMaxIdentifierLength();
        if (Encoding.UTF8.GetByteCount(index) > limit)
            throw new ArgumentException(
                $"Use a shorter table name: '{index}' exceeds the limit of {limit} bytes for a name.",
                nameof(table)
            );

        PartitionedRecords.RequireSaveGuard(model);
        var row = model.Entity<AgentCheckpoint>();
        row.ToTable(table, schema);
        row.HasKey(x => new
            {
                x.PartitionKey,
                x.ConversationKey,
                x.CheckpointId,
            })
            .HasName($"pk_{table}");
        row.Property(x => x.PartitionKey)
            .HasColumnName("partition_key")
            .HasMaxLength(PartitionedRecords.MaxKeyLength);
        row.Property(x => x.ConversationKey)
            .HasColumnName("conversation_key")
            .HasMaxLength(PartitionedRecords.MaxKeyLength);
        row.Property(x => x.SessionId)
            .HasColumnName("session_id")
            .HasMaxLength(PartitionedRecords.MaxKeyLength);
        row.Property(x => x.CheckpointId)
            .HasColumnName("checkpoint_id")
            .HasMaxLength(PartitionedRecords.MaxKeyLength);
        row.Property(x => x.ParentId)
            .HasColumnName("parent_id")
            .HasMaxLength(PartitionedRecords.MaxKeyLength);
        row.Property(x => x.Sequence).HasColumnName("sequence");
        row.HasIndex(x => new
            {
                x.PartitionKey,
                x.ConversationKey,
                x.SessionId,
                x.Sequence,
            })
            .IsUnique()
            .HasDatabaseName(index);
        row.Property(x => x.Payload).HasColumnName("payload").IsRequired();
        row.Property(x => x.RecordedAt).HasColumnName("recorded_at");
        return row;
    }
}
