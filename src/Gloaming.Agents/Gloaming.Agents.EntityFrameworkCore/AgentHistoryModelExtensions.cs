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

    /// <summary>Rejects retained-record mutation and foreign-partition inserts in every native save path.</summary>
    /// <remarks>
    /// Call from both native SaveChanges overrides of a context that does not register
    /// <see cref="AgentHistoryCapabilityRegistration.AddAgentHistoryValidation{TContext}" />.
    /// </remarks>
    public static void ValidateAgentHistoryChanges(this DbContext database, string partitionKey)
    {
        ArgumentNullException.ThrowIfNull(database);
        PartitionedRecords.RequireKey(partitionKey, nameof(partitionKey));

        database.ChangeTracker.DetectChanges();
        PartitionedRecords.ValidateTracked<AgentHistorySnapshot>(
            database,
            record => record.PartitionKey,
            () => partitionKey
        );
    }
}
