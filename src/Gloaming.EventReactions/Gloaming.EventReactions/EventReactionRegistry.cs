namespace Gloaming.EventReactions;

/// <summary>The reactions of one module, by the exact type of the event they react to.</summary>
/// <remarks>Creating a dispatcher over it freezes it.</remarks>
/// <typeparam name="TModule">The type that names the consumer's module.</typeparam>
public sealed class EventReactionRegistry<TModule>
{
    private readonly Dictionary<Type, List<Binding>> _bindings = [];
    private bool _frozen;

    /// <summary>Adds a reaction to events of exactly one type.</summary>
    /// <remarks>The reactions to a type run in the order they were added.</remarks>
    /// <typeparam name="TEvent">The event's runtime type; a reaction to a base type or interface
    /// does not receive it.</typeparam>
    /// <param name="reaction">The reaction.</param>
    /// <exception cref="InvalidOperationException">A dispatcher has frozen the registry, or this
    /// instance is already added for this event type.</exception>
    public void Add<TEvent>(IEventReaction<TEvent> reaction)
        where TEvent : notnull
    {
        ArgumentNullException.ThrowIfNull(reaction);
        if (_frozen)
            throw new InvalidOperationException(
                "Registration is fixed before constructing a dispatcher."
            );

        if (!_bindings.TryGetValue(typeof(TEvent), out var bindings))
        {
            bindings = [];
            _bindings.Add(typeof(TEvent), bindings);
        }

        if (bindings.Any(binding => ReferenceEquals(binding.Instance, reaction)))
            throw new InvalidOperationException(
                "The same reaction instance is already registered for this event."
            );

        var sync = reaction as ISynchronousEventReaction<TEvent>;
        bindings.Add(
            new Binding(
                reaction,
                sync is null ? null : eventData => sync.Handle((TEvent)eventData),
                (eventData, token) => reaction.HandleAsync((TEvent)eventData, token)
            )
        );
    }

    internal void Freeze() => _frozen = true;

    internal IReadOnlyList<Binding> For(object eventData) =>
        _bindings.TryGetValue(eventData.GetType(), out var bindings)
            ? bindings
            : throw new InvalidOperationException(
                $"No reaction is registered for {eventData.GetType().Name} in this module."
            );

    internal sealed record Binding(
        object Instance,
        Action<object>? Sync,
        Func<object, CancellationToken, Task> Async
    );
}
