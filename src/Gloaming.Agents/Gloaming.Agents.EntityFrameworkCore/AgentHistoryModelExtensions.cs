using Gloaming.EntityFrameworkCore;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Gloaming.Agents.EntityFrameworkCore;

/// <summary>Explicit module-owned mapping and tracked-save validation.</summary>
public static class AgentHistoryModelExtensions
{
    internal const string CapabilityKey = "agent-history";

    /// <summary>Maps this capability independently into the consumer's schema and requires its save validation.</summary>
    /// <remarks>Maps key and parent-reference columns with a maximum length of 200 characters; EF's SQLite provider declares no length.</remarks>
    public static EntityTypeBuilder<AgentHistorySnapshot> ConfigureAgentHistory(
        this ModelBuilder model,
        string schema,
        string table = "agent_history"
    )
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);

        model.RequireGloamingCapability(
            AgentHistoryModelExtensions.CapabilityKey,
            nameof(AgentHistoryCapabilityRegistration.AddAgentHistoryValidation)
        );
        var row = model.Entity<AgentHistorySnapshot>();
        row.ToTable(table, schema);
        row.HasKey(x => new
        {
            x.PartitionKey,
            x.ConversationKey,
            x.Id,
        });
        row.Property(x => x.PartitionKey).HasMaxLength(PartitionedRecords.MaxKeyLength);
        row.Property(x => x.ConversationKey).HasMaxLength(PartitionedRecords.MaxKeyLength);
        row.Property(x => x.AgentKey).HasMaxLength(PartitionedRecords.MaxKeyLength);
        row.Property(x => x.SessionKey).HasMaxLength(PartitionedRecords.MaxKeyLength);
        row.Property(x => x.Id).HasMaxLength(PartitionedRecords.MaxKeyLength);
        row.Property(x => x.ParentId).HasMaxLength(PartitionedRecords.MaxKeyLength);
        row.Property(x => x.Messages).IsRequired();
        return row;
    }
}
