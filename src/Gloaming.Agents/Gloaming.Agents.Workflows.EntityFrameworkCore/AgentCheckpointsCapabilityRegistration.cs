using Gloaming.EntityFrameworkCore;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Agents.Workflows.EntityFrameworkCore;

/// <summary>Registers the save guard for agent checkpoints with the save coordinator.</summary>
public static class AgentCheckpointsCapabilityRegistration
{
    /// <summary>Registers validation for one context; the scoped context installs ConfigureGloamingCapabilities.</summary>
    /// <remarks>The first registration of this capability for a context wins; later calls are ignored.</remarks>
    /// <param name="services">The application's service collection.</param>
    /// <param name="partitionKey">Returns the context's admitted partition key. It is called only when a save inserts a checkpoint.</param>
    public static IServiceCollection AddAgentCheckpointsValidation<TContext>(
        this IServiceCollection services,
        Func<TContext, string> partitionKey
    )
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(partitionKey);

        return services.TryAddGloamingCapability<TContext>(
            AgentCheckpointsModelExtensions.CapabilityKey,
            CapabilityPhase.Validate,
            (_, context) =>
                PartitionedRecords.ValidateTracked<AgentCheckpoint>(
                    context,
                    record => record.PartitionKey,
                    () => partitionKey(context)
                )
        );
    }
}
