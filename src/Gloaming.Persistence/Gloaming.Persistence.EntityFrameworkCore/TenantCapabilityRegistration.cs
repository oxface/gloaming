using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Persistence.EntityFrameworkCore;

/// <summary>Registers the save guard for this capability with the save coordinator.</summary>
public static class TenantCapabilityRegistration
{
    /// <summary>Registers validation for one context; configuration and worker activation remain explicit.</summary>
    /// <remarks>
    /// Each tenant-owned write is checked against the operation tenant that the entity's ownership
    /// filter reads: the context member the <c>HasTenantOwnership</c> key expression named, read
    /// on the saving context, whatever its accessibility. The key type is each ownership
    /// property's CLR type. Repeated registration for a context is ignored.
    /// </remarks>
    /// <typeparam name="TContext">The saving context.</typeparam>
    /// <param name="services">The application's service collection.</param>
    /// <returns><paramref name="services"/>.</returns>
    public static IServiceCollection AddTenantOwnershipValidation<TContext>(
        this IServiceCollection services
    )
        where TContext : DbContext =>
        services.TryAddGloamingCapability<TContext, OwnershipGuard<TContext>>();

    private sealed class OwnershipGuard<TContext> : ISaveCapability<TContext>
        where TContext : DbContext
    {
        public string Key => TenantOwnershipMetadata.Capability;

        public CapabilityPhase Phase => CapabilityPhase.Validate;

        public void Run(TContext context) => context.ValidateTenantChanges();
    }
}
