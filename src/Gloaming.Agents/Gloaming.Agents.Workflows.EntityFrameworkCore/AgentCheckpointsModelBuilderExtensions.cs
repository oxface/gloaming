using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Gloaming.Agents.Workflows.EntityFrameworkCore;

/// <summary>Explicit module-owned mapping, which requires the save guard for partitioned records.</summary>
public static class AgentCheckpointsModelBuilderExtensions
{
    /// <summary>Maps this capability independently into the consumer's schema and requires its save guard.</summary>
    /// <remarks>Names every column in <c>snake_case</c>, the partition column <c>partition_key</c>. Maps key, session and parent-reference columns with a maximum length of 200 characters; EF's SQLite provider declares no length.</remarks>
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
