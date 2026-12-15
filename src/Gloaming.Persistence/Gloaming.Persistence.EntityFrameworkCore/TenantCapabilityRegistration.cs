using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Persistence.EntityFrameworkCore;

/// <summary>Registers the save guard for this capability with the save coordinator.</summary>
public static class TenantCapabilityRegistration
{
    /// <summary>Registers validation for one context; configuration and worker activation remain explicit.</summary>
    public static IServiceCollection AddTenantOwnershipValidation<TContext, TKey>(
        this IServiceCollection services,
        Func<TContext, TKey> requireTenant
    )
        where TContext : DbContext
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(requireTenant);

        return services.TryAddGloamingCapability<TContext>(
            TenantOwnershipMetadata.Capability,
            CapabilityPhase.Validate,
            (_, context) => context.ValidateTenantChanges(() => requireTenant(context))
        );
    }
}
