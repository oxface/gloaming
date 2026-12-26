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
    /// SQLite provider declares no length.
    /// </remarks>
    /// <param name="model">The model of the context that stores the checkpoints.</param>
    /// <param name="schema">The table's schema.</param>
    /// <param name="table">The table's name.</param>
    /// <returns>The checkpoint's entity builder, for further mapping.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="model"/>, <paramref name="schema"/> or <paramref name="table"/> is null.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="schema"/> or <paramref name="table"/> is blank.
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

        PartitionedRecords.RequireSaveGuard(model);
        var row = model.Entity<AgentCheckpoint>();
        row.ToTable(table, schema);
        row.HasKey(x => new
        {
            x.PartitionKey,
            x.ConversationKey,
            x.CheckpointId,
        });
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
            .IsUnique();
        row.Property(x => x.Payload).HasColumnName("payload").IsRequired();
        return row;
    }
}
