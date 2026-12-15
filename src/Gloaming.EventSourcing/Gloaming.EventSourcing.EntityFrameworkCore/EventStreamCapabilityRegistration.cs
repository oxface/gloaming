using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>Registers the save guard for this capability with the save coordinator.</summary>
public static class EventStreamCapabilityRegistration
{
    /// <summary>Registers validation for one context; configuration and worker activation remain explicit.</summary>
    public static IServiceCollection AddEventStreamValidation<TContext>(
        this IServiceCollection services
    )
        where TContext : DbContext =>
        services.TryAddGloamingCapability<TContext>(
            RequiredInlineStateExtensions.Capability,
            CapabilityPhase.Validate,
            (_, context) => context.ValidateEventStreamChanges(),
            (_, context, cancellationToken) =>
                RequiredInlineStateExtensions.ValidateEventStreamChangesAsync(
                    context,
                    cancellationToken
                )
        );
}
