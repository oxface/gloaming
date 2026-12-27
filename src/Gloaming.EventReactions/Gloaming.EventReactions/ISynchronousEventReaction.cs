namespace Gloaming.EventReactions;

/// <summary>A reaction that a synchronous dispatch can run.</summary>
/// <remarks>Implement it beside <see cref="IEventReaction{TEvent}"/>, without blocking on
/// asynchronous work.</remarks>
/// <typeparam name="TEvent">The type of the event.</typeparam>
public interface ISynchronousEventReaction<in TEvent>
    where TEvent : notnull
{
    /// <summary>Reacts to one event synchronously, inside the operation that dispatches
    /// it.</summary>
    /// <param name="eventData">The event.</param>
    void Handle(TEvent eventData);
}
