using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Gloaming.Agents.Workflows.EntityFrameworkCore;

/// <summary>Explicit module-owned mapping and tracked-save validation.</summary>
public static class AgentCheckpointsModelExtensions
{
    /// <summary>Maps this capability independently into the consumer's schema and requires its save validation.</summary>
    /// <remarks>Key, session and parent-reference columns hold at most 200 characters.</remarks>
    public static EntityTypeBuilder<AgentCheckpoint> ConfigureAgentCheckpoints(
        this ModelBuilder model,
        string schema,
        string table = "agent_checkpoints"
    )
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);

        model.RequireGloamingCapability(
            AgentCheckpointRules.CapabilityKey,
            nameof(AgentCheckpointsCapabilityRegistration.AddAgentCheckpointsValidation)
        );
        var row = model.Entity<AgentCheckpoint>();
        row.ToTable(table, schema);
        row.HasKey(x => new
        {
            x.PartitionKey,
            x.ConversationKey,
            x.CheckpointId,
        });
        row.Property(x => x.PartitionKey).HasMaxLength(AgentCheckpointRules.MaxKeyLength);
        row.Property(x => x.ConversationKey).HasMaxLength(AgentCheckpointRules.MaxKeyLength);
        row.Property(x => x.SessionId).HasMaxLength(AgentCheckpointRules.MaxKeyLength);
        row.Property(x => x.CheckpointId).HasMaxLength(AgentCheckpointRules.MaxKeyLength);
        row.Property(x => x.ParentId).HasMaxLength(AgentCheckpointRules.MaxKeyLength);
        row.HasIndex(x => new
            {
                x.PartitionKey,
                x.ConversationKey,
                x.SessionId,
                x.Sequence,
            })
            .IsUnique();
        row.Property(x => x.Payload).IsRequired();
        return row;
    }

    /// <summary>Rejects retained-record mutation and foreign-partition inserts in every native save path.</summary>
    /// <remarks>
    /// Call from both native SaveChanges overrides of a context that does not register
    /// <see cref="AgentCheckpointsCapabilityRegistration.AddAgentCheckpointsValidation{TContext}" />.
    /// </remarks>
    public static void ValidateAgentCheckpointsChanges(this DbContext database, string partitionKey)
    {
        ArgumentNullException.ThrowIfNull(database);
        AgentCheckpointRules.RequireKey(partitionKey, nameof(partitionKey));

        database.ChangeTracker.DetectChanges();
        AgentCheckpointRules.ValidateTracked(database, () => partitionKey);
    }
}
