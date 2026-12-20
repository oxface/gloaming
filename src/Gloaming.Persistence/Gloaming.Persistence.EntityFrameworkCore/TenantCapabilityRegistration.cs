using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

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
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(requireTenant);

        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<ISaveCapability<TContext>>(
                new OwnershipGuard<TContext, TKey>(requireTenant)
            )
        );
        return services;
    }

    private sealed class OwnershipGuard<TContext, TKey>(Func<TContext, TKey> requireTenant)
        : ISaveCapability<TContext>
        where TContext : DbContext
        where TKey : notnull
    {
        public string Key => TenantOwnershipMetadata.Capability;

        public CapabilityPhase Phase => CapabilityPhase.Validate;

        public void Run(TContext context) =>
            context.ValidateTenantChanges(() => requireTenant(context));
    }
}
