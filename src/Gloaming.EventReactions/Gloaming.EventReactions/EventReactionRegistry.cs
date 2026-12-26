namespace Gloaming.EventReactions;

/// <summary>The reactions of one module, by the exact type of the event they react to.</summary>
/// <remarks>Creating a dispatcher over it freezes it.</remarks>
/// <typeparam name="TModule">The type that names the consumer's module.</typeparam>
public sealed class EventReactionRegistry<TModule>
{
    private readonly Dictionary<Type, List<Handler>> _handlers = [];
    private bool _frozen;

    /// <summary>Adds a reaction to events of exactly one type.</summary>
    /// <remarks>The reactions to a type run in the order they were added.</remarks>
    /// <typeparam name="TEvent">The event's runtime type; a reaction to a base type or interface
    /// does not receive it.</typeparam>
    /// <param name="handler">The reaction.</param>
    /// <exception cref="InvalidOperationException">A dispatcher has frozen the registry, or this
    /// instance is already added for this event type.</exception>
    public void Add<TEvent>(IEventReaction<TEvent> handler)
        where TEvent : notnull
    {
        ArgumentNullException.ThrowIfNull(handler);
        if (_frozen)
            throw new InvalidOperationException(
                "Registration is fixed before constructing a dispatcher."
            );

        if (!_handlers.TryGetValue(typeof(TEvent), out var bindings))
        {
            bindings = [];
            _handlers.Add(typeof(TEvent), bindings);
        }

        if (bindings.Any(binding => ReferenceEquals(binding.Instance, handler)))
            throw new InvalidOperationException(
                "The same handler instance is already registered for this event."
            );

        var sync = handler as ISynchronousEventReaction<TEvent>;
        bindings.Add(
            new Handler(
                handler,
                sync is null ? null : fact => sync.Handle((TEvent)fact),
                (fact, token) => handler.HandleAsync((TEvent)fact, token)
            )
        );
    }

    internal void Freeze() => _frozen = true;

    internal IReadOnlyList<Handler> For(object fact) =>
        _handlers.TryGetValue(fact.GetType(), out var bindings)
            ? bindings
            : throw new InvalidOperationException(
                $"No handler is registered for {fact.GetType().Name} in this module."
            );

    internal sealed record Handler(
        object Instance,
        Action<object>? Sync,
        Func<object, CancellationToken, Task> Async
    );
}
