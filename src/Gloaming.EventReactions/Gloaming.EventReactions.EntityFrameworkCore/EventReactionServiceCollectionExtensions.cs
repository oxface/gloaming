using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Gloaming.EventReactions.EntityFrameworkCore;

/// <summary>Context-typed dependency registration and model selection for local reactions run by the save coordinator.</summary>
public static class EventReactionServiceCollectionExtensions
{
    private const string CapabilityKey = "event-reactions";

    /// <summary>Marks this native model as requiring the event-reactions capability, which AddEventReactions registers with the save coordinator.</summary>
    public static ModelBuilder ConfigureEventReactions(this ModelBuilder model) =>
        model.RequireGloamingCapability(CapabilityKey, nameof(AddEventReactions));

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
            (provider, options) => options.ConfigureGloamingCapabilities<TContext>(provider)
        );
    }

    // Dispatches the events the save's sources raise, in the operation's scope.
    private sealed class Reactions<TContext, TModule>(
        IServiceProvider provider,
        EventReactionRegistration<TContext, TModule> registration
    ) : ISaveCapability<TContext>
        where TContext : DbContext
    {
        public string Key => CapabilityKey;

        public CapabilityPhase Phase => CapabilityPhase.Prepare;

        public void Run(TContext context) =>
            provider
                .GetRequiredService<EventReactionDispatcher<TModule>>()
                .Dispatch(new SaveSources<TContext, TModule>(context, provider, registration));

        public Task RunAsync(TContext context, CancellationToken cancellationToken) =>
            provider
                .GetRequiredService<EventReactionDispatcher<TModule>>()
                .DispatchAsync(
                    new SaveSources<TContext, TModule>(context, provider, registration),
                    cancellationToken
                );
    }

    // A save's buffers on each wave: the registration's selected sources. Handling any pending
    // event requires the owning transaction.
    private sealed class SaveSources<TContext, TModule>(
        TContext context,
        IServiceProvider provider,
        EventReactionRegistration<TContext, TModule> registration
    ) : IPendingEventSource
        where TContext : DbContext
    {
        public IEnumerable<PendingEvents> Collect()
        {
            var sources = registration.Collect(provider, context).ToArray();
            if (
                (
                    provider.GetRequiredService<EventReactionDispatcher<TModule>>().PendingCount > 0
                    || sources.Any(source => source.Count > 0)
                ) && context.Database.CurrentTransaction is null
            )
                throw new InvalidOperationException(
                    "Begin the owning transaction before handling domain events."
                );

            return sources;
        }
    }

    private sealed class ContextRegistration<TContext>
        where TContext : DbContext;

    // Only a save of a model that declares the capability dispatches raised events, so the sink
    // refuses them for any other model rather than buffer events nothing would handle.
    private sealed class ModuleSink<TContext, TModule>(IServiceProvider provider)
        : IEventSink<TModule>
        where TContext : DbContext
    {
        private EventReactionDispatcher<TModule>? _dispatcher;

        public void Raise(object fact)
        {
            if (_dispatcher is null)
            {
                if (
                    !provider
                        .GetRequiredService<TContext>()
                        .Model.RequiresGloamingCapability(CapabilityKey)
                )
                    throw new InvalidOperationException(
                        $"Call ConfigureEventReactions in {typeof(TContext).Name}'s model; without it no save dispatches the events raised for {typeof(TModule).Name}."
                    );

                _dispatcher = provider.GetRequiredService<EventReactionDispatcher<TModule>>();
            }

            _dispatcher.Sink.Raise(fact);
        }
    }
}
