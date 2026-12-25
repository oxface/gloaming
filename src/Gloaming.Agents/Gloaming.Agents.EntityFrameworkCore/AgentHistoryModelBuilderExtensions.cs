using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Gloaming.Agents.EntityFrameworkCore;

/// <summary>Explicit module-owned mapping, which requires the save guard for partitioned records.</summary>
public static class AgentHistoryModelBuilderExtensions
{
    /// <summary>Maps this capability independently into the consumer's schema and requires its save guard.</summary>
    /// <remarks>Names every column in <c>snake_case</c>, the partition column <c>partition_key</c>. Maps key and parent-reference columns with a maximum length of 200 characters; EF's SQLite provider declares no length.</remarks>
    public static EntityTypeBuilder<AgentHistorySnapshot> ConfigureAgentHistory(
        this ModelBuilder model,
        string schema,
        string table = "agent_history"
    )
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);

        PartitionedRecords.RequireSaveGuard(model);
        var row = model.Entity<AgentHistorySnapshot>();
        row.ToTable(table, schema);
        row.HasKey(x => new
        {
            x.PartitionKey,
            x.ConversationKey,
            x.Id,
        });
        row.Property(x => x.PartitionKey)
            .HasColumnName("partition_key")
            .HasMaxLength(PartitionedRecords.MaxKeyLength);
        row.Property(x => x.ConversationKey)
            .HasColumnName("conversation_key")
            .HasMaxLength(PartitionedRecords.MaxKeyLength);
        row.Property(x => x.AgentKey)
            .HasColumnName("agent_key")
            .HasMaxLength(PartitionedRecords.MaxKeyLength);
        row.Property(x => x.SessionKey)
            .HasColumnName("session_key")
            .HasMaxLength(PartitionedRecords.MaxKeyLength);
        row.Property(x => x.Id).HasColumnName("id").HasMaxLength(PartitionedRecords.MaxKeyLength);
        row.Property(x => x.ParentId)
            .HasColumnName("parent_id")
            .HasMaxLength(PartitionedRecords.MaxKeyLength);
        row.Property(x => x.Messages).HasColumnName("messages").IsRequired();
        return row;
    }
}
