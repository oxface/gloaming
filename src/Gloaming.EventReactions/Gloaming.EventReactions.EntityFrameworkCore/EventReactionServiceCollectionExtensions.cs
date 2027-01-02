using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Gloaming.EventReactions.EntityFrameworkCore;

/// <summary>Registers event reactions for an EF context.</summary>
public static class EventReactionServiceCollectionExtensions
{
    internal const string CapabilityKey = "event-reactions";

    /// <summary>Registers the reactions and event sources of one context and module, and installs
    /// the save coordinator that runs them.</summary>
    /// <remarks>
    /// <para>Call it once for a context, with a <typeparamref name="TModule"/> that no other
    /// context uses, and call
    /// <see cref="EventReactionModelBuilderExtensions.HasEventReactions"/> in the context's
    /// model. It registers a scoped <see cref="EventReactionDispatcher{TModule}"/> and
    /// <see cref="IEventSink{TModule}"/>.</para>
    /// <para>When the context's model does not declare event reactions, the sink refuses an event
    /// with <see cref="InvalidOperationException"/>. Every save then fails with the same type, with
    /// or without events, on the options that EF's dependency injection builds for
    /// <typeparamref name="TContext"/>. Options built by hand don't have this check, also when they
    /// call <c>UseGloamingSaveCoordinator</c>: a save on them leaves the events unhandled without an
    /// error.</para>
    /// <para>A save also fails when it has events to dispatch and the context has no
    /// open transaction, and when the reactions would receive another instance of the context than
    /// the one that saves, and either it has events to dispatch or the context's options were built
    /// with the root provider.</para>
    /// </remarks>
    /// <typeparam name="TContext">The context whose saves run the reactions.</typeparam>
    /// <typeparam name="TModule">The type that names the consumer's module.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Adds the reactions and sources.</param>
    /// <returns>The same service collection, for chaining.</returns>
    /// <exception cref="InvalidOperationException">Event reactions are already registered for
    /// <typeparamref name="TContext"/> or with <typeparamref name="TModule"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="EventReactionRegistration{TContext, TModule}.MaxReactionInvocations"/>
    /// is zero or negative.</exception>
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
                $"{typeof(ISaveCapability<TContext>)} is already registered for event reactions; "
                    + "register event reactions only once for a context and combine its "
                    + "reactions and sources in that registration."
            );

        if (
            services.Any(service =>
                !service.IsKeyedService
                && service.ServiceType == typeof(EventReactionDispatcher<TModule>)
            )
        )
            throw new InvalidOperationException(
                $"{typeof(EventReactionDispatcher<TModule>)} is already registered; "
                    + "use a distinct event-reaction tag for each context."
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
            (provider, options) =>
                options
                    .AddInterceptors(DeclarationCheck.Instance)
                    .UseGloamingSaveCoordinator<TContext>(provider)
        );
    }
}
