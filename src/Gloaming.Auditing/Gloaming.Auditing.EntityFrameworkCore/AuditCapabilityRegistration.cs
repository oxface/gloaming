using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Auditing.EntityFrameworkCore;

/// <summary>Registers the save guard for this capability with the save coordinator.</summary>
public static class AuditCapabilityRegistration
{
    /// <summary>Registers validation for one context; configuration and worker activation remain explicit.</summary>
    public static IServiceCollection AddAuditValidation<TContext>(this IServiceCollection services)
        where TContext : DbContext =>
        services.TryAddGloamingCapability<TContext>(
            AuditModelMetadata.CapabilityKey,
            CapabilityPhase.Validate,
            (_, context) => context.ValidateAuditChanges(),
            (_, context, cancellationToken) => context.ValidateAuditChangesAsync(cancellationToken)
        );
}
