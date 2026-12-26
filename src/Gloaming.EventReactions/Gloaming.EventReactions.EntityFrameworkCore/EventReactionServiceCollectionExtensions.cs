using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Gloaming.EventReactions.EntityFrameworkCore;

/// <summary>Context-typed dependency registration for local reactions run by the save coordinator.</summary>
public static class EventReactionServiceCollectionExtensions
{
    internal const string CapabilityKey = "event-reactions";

    /// <summary>Registers scoped reactions and explicit sources for one typed context/module, and installs the save coordinator that dispatches to them.</summary>
    public static IServiceCollection AddEventReactions<TContext, TModule>(
        this IServiceCollection services,
        Action<EventReactionRegistration<TContext, TModule>> configure
    )
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        if (services.Any(service => service.ServiceType == typeof(ContextRegistration<TContext>)))
            throw new InvalidOperationException(
                $"Register event reactions only once for {typeof(TContext).Name}; combine its reactions and sources in that registration."
            );

        if (
            services.Any(service =>
                !service.IsKeyedService
                && service.ServiceType == typeof(EventReactionDispatcher<TModule>)
            )
        )
            throw new InvalidOperationException(
                $"Use a distinct event-reaction tag for each context; {typeof(TModule).Name} is already registered."
            );

        var registration = new EventReactionRegistration<TContext, TModule>(services);
        configure(registration);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(registration.MaxReactionInvocations);
        services.AddSingleton(new ContextRegistration<TContext>());
        services.TryAddSingleton(provider => new RootServiceProvider(provider));
        services.AddScoped(registration.CreateDispatcher);
        services.AddScoped<IEventSink<TModule>>(provider => new ModuleSink<TContext, TModule>(
            provider
        ));
        services.TryAddEnumerable(
            ServiceDescriptor.Scoped<ISaveCapability<TContext>, Reactions<TContext, TModule>>(
                provider => new(provider, registration)
            )
        );
        return services.ConfigureDbContext<TContext>(
            (provider, options) => options.UseGloamingSaveCoordinator<TContext>(provider)
        );
    }
}
