using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Gloaming.Agents.EntityFrameworkCore;

/// <summary>Explicit module-owned mapping and tracked-save validation.</summary>
public static class AgentHistoryModelExtensions
{
    /// <summary>Maps this capability independently into the consumer's schema and requires its save validation.</summary>
    /// <remarks>Key and parent-reference columns hold at most 200 characters.</remarks>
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
            AgentHistoryRules.CapabilityKey,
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
        row.Property(x => x.PartitionKey).HasMaxLength(AgentHistoryRules.MaxKeyLength);
        row.Property(x => x.ConversationKey).HasMaxLength(AgentHistoryRules.MaxKeyLength);
        row.Property(x => x.AgentKey).HasMaxLength(AgentHistoryRules.MaxKeyLength);
        row.Property(x => x.SessionKey).HasMaxLength(AgentHistoryRules.MaxKeyLength);
        row.Property(x => x.Id).HasMaxLength(AgentHistoryRules.MaxKeyLength);
        row.Property(x => x.ParentId).HasMaxLength(AgentHistoryRules.MaxKeyLength);
        row.Property(x => x.Messages).IsRequired();
        return row;
    }

    /// <summary>Rejects retained-record mutation and foreign-partition inserts in every native save path.</summary>
    /// <remarks>
    /// Call from both native SaveChanges overrides of a context that does not register
    /// <see cref="AgentHistoryCapabilityRegistration.AddAgentHistoryValidation{TContext}" />.
    /// </remarks>
    public static void ValidateAgentHistoryChanges(this DbContext database, string partitionKey)
    {
        ArgumentNullException.ThrowIfNull(database);
        AgentHistoryRules.RequireKey(partitionKey, nameof(partitionKey));

        database.ChangeTracker.DetectChanges();
        AgentHistoryRules.ValidateTracked(database, () => partitionKey);
    }
}
