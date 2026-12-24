using Gloaming.EntityFrameworkCore;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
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

        public void Run(TContext context)
        {
            var sources = Admit(context);
            provider.GetRequiredService<EventReactionDispatcher<TModule>>().Dispatch(sources);
        }

        public Task RunAsync(TContext context, CancellationToken cancellationToken)
        {
            var sources = Admit(context);
            return provider
                .GetRequiredService<EventReactionDispatcher<TModule>>()
                .DispatchAsync(sources, cancellationToken);
        }

        // The reactions take TContext from this provider, so what they add for a save on another
        // instance is lost. The root provider doesn't see the events a request scope raised, so
        // there the save is refused with nothing pending too. This runs before the dispatch: a
        // failure inside it would mark the dispatcher failed, and the root's serves later saves.
        private SaveSources<TContext, TModule> Admit(TContext context)
        {
            var sources = new SaveSources<TContext, TModule>(context, provider, registration);
            if (
                provider.GetService<TContext>() is { } received
                && !ReferenceEquals(received, context)
                && (
                    ReferenceEquals(
                        provider,
                        provider.GetRequiredService<RootServiceProvider>().Provider
                    ) || sources.HasPending()
                )
            )
                throw new InvalidOperationException(
                    $"Event reactions of {typeof(TContext).Name} would receive another instance of it than the one saving: register it with AddDbContext, context and options both scoped (a singleton factory registered before AddDbContext leaves singleton options), and save the instance that the operation's scope provides."
                );

            return sources;
        }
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
            if (HasPending(sources) && CallerTransaction.FindOpen(context) is null)
                throw new InvalidOperationException(
                    "Begin the owning transaction before handling domain events."
                );

            return sources;
        }

        internal bool HasPending() => HasPending(registration.Collect(provider, context).ToArray());

        private bool HasPending(PendingEvents[] sources) =>
            provider.GetRequiredService<EventReactionDispatcher<TModule>>().PendingCount > 0
            || sources.Any(source => source.Count > 0);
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
