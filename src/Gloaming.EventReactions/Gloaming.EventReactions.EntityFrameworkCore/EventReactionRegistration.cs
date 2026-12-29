using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Gloaming.EventReactions.EntityFrameworkCore;

/// <summary>Configures the reactions and event sources of one context and module.</summary>
/// <typeparam name="TContext">The context whose saves run the reactions.</typeparam>
/// <typeparam name="TModule">The type that names the consumer's module.</typeparam>
public sealed class EventReactionRegistration<TContext, TModule>
    where TContext : DbContext
{
    private readonly IServiceCollection _services;
    private readonly List<Action<EventReactionRegistry<TModule>, IServiceProvider>> _bindings = [];
    private readonly HashSet<(Type Event, Type Reaction)> _reactions = [];
    private readonly List<Func<IServiceProvider, TContext, IEnumerable<PendingEvents>>> _sources =
    [];

    internal EventReactionRegistration(IServiceCollection services) => _services = services;

    /// <summary>The most reaction calls that one save makes, across all its waves.</summary>
    /// <remarks>128 unless set. It must be positive, and a save that needs more calls fails with
    /// <see cref="InvalidOperationException"/>. Policy, to stop a cascade that does not end: a
    /// context whose saves need more calls can set a higher number.</remarks>
    public int MaxReactionInvocations { get; set; } = 128;

    /// <summary>Adds a reaction to events of exactly one type.</summary>
    /// <remarks>The reactions to a type run in the order they were added.
    /// <typeparamref name="TReaction"/> is registered as scoped unless it is already registered, and
    /// is resolved when its first event is dispatched.</remarks>
    /// <typeparam name="TEvent">The type of the event.</typeparam>
    /// <typeparam name="TReaction">The reaction.</typeparam>
    /// <returns>This registration, for chaining.</returns>
    /// <exception cref="InvalidOperationException">This reaction is already added for this event
    /// type.</exception>
    public EventReactionRegistration<TContext, TModule> AddReaction<TEvent, TReaction>()
        where TEvent : notnull
        where TReaction : class, IEventReaction<TEvent>
    {
        Claim<TEvent, TReaction>();

        _services.TryAddScoped<TReaction>();
        return Bind<TEvent, TReaction>();
    }

    // A repeated pair would wrap the reaction in a second deferred binding and run it twice.
    private void Claim<TEvent, TReaction>()
    {
        if (!_reactions.Add((typeof(TEvent), typeof(TReaction))))
            throw new InvalidOperationException(
                $"{typeof(TReaction).Name} already reacts to {typeof(TEvent).Name} in this registration."
            );
    }

    private EventReactionRegistration<TContext, TModule> Bind<TEvent, TReaction>()
        where TEvent : notnull
        where TReaction : class, IEventReaction<TEvent>
    {
        _bindings.Add(
            (registry, provider) =>
            {
                var reaction = new Lazy<TReaction>(provider.GetRequiredService<TReaction>);
                if (typeof(ISynchronousEventReaction<TEvent>).IsAssignableFrom(typeof(TReaction)))
                    registry.Add<TEvent>(new DeferredSyncReaction<TEvent, TReaction>(reaction));
                else
                    registry.Add<TEvent>(new DeferredReaction<TEvent, TReaction>(reaction));
            }
        );
        return this;
    }

    /// <summary>Adds a source whose buffers each save takes events from.</summary>
    /// <remarks>On every wave the save resolves <typeparamref name="TSource"/> from the provider
    /// that the context's options were built with, so a source can take the operation's scoped
    /// services in its constructor. It is registered as scoped unless it is already registered. A
    /// registration of your own must return, on every wave, the buffers that the operation raised
    /// its events on: a transient source with a buffer of its own is empty, and the save loses
    /// those events without an error. No source is found by itself.</remarks>
    /// <typeparam name="TSource">The source.</typeparam>
    /// <returns>This registration, for chaining.</returns>
    public EventReactionRegistration<TContext, TModule> CollectSources<TSource>()
        where TSource : class, IPendingEventSource
    {
        _services.TryAddScoped<TSource>();
        _sources.Add((provider, _) => provider.GetRequiredService<TSource>().Collect());
        return this;
    }

    /// <summary>Adds the buffer of each tracked entity of a type to the buffers that a save takes
    /// events from.</summary>
    /// <typeparam name="TEntity">The entity type, or a base type or interface of the
    /// entities.</typeparam>
    /// <param name="selectEvents">Returns an entity's buffer.</param>
    /// <returns>This registration, for chaining.</returns>
    public EventReactionRegistration<TContext, TModule> CollectFrom<TEntity>(
        Func<TEntity, PendingEvents> selectEvents
    )
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(selectEvents);

        _sources.Add(
            (_, context) =>
                context
                    .ChangeTracker.Entries<TEntity>()
                    .Select(entry => selectEvents(entry.Entity))
                    .ToArray()
        );
        return this;
    }

    internal EventReactionDispatcher<TModule> CreateDispatcher(IServiceProvider provider)
    {
        var registry = new EventReactionRegistry<TModule>();
        foreach (var bind in _bindings)
            bind(registry, provider);

        return new(registry, new PendingEvents(), MaxReactionInvocations);
    }

    internal IEnumerable<PendingEvents> Collect(IServiceProvider provider, TContext context) =>
        _sources.SelectMany(source => source(provider, context));

    private class DeferredReaction<TEvent, TReaction>(Lazy<TReaction> reaction)
        : IEventReaction<TEvent>
        where TEvent : notnull
        where TReaction : IEventReaction<TEvent>
    {
        protected TReaction Instance => reaction.Value;

        public Task HandleAsync(TEvent eventData, CancellationToken cancellationToken) =>
            Instance.HandleAsync(eventData, cancellationToken);
    }

    private sealed class DeferredSyncReaction<TEvent, TReaction>(Lazy<TReaction> reaction)
        : DeferredReaction<TEvent, TReaction>(reaction),
            ISynchronousEventReaction<TEvent>
        where TEvent : notnull
        where TReaction : IEventReaction<TEvent>
    {
        public void Handle(TEvent eventData) =>
            ((ISynchronousEventReaction<TEvent>)Instance).Handle(eventData);
    }
}
