using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Agents.EntityFrameworkCore;

/// <summary>Registers model-selected tracked-save validation for agent history.</summary>
public static class AgentHistoryCapabilityRegistration
{
    /// <summary>Registers validation for one context; the scoped context installs ConfigureGloamingCapabilities.</summary>
    /// <remarks>The first registration of this capability for a context wins; later calls are ignored.</remarks>
    /// <param name="services">The application's service collection.</param>
    /// <param name="partitionKey">Returns the context's admitted partition key. It is called only when a save inserts history.</param>
    public static IServiceCollection AddAgentHistoryValidation<TContext>(
        this IServiceCollection services,
        Func<TContext, string> partitionKey
    )
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(partitionKey);

        return services.TryAddGloamingCapability<TContext>(
            AgentHistoryRules.CapabilityKey,
            CapabilityPhase.Validate,
            (_, context) => AgentHistoryRules.ValidateTracked(context, () => partitionKey(context))
        );
    }
}
