namespace Gloaming.EventReactions;

/// <summary>A reaction to events of one exact type.</summary>
/// <typeparam name="TEvent">The type of the event.</typeparam>
public interface IEventReaction<in TEvent>
    where TEvent : notnull
{
    /// <summary>Reacts to one event, inside the operation that dispatches it.</summary>
    /// <remarks>The operation's transaction can still roll back, so hand an external effect off
    /// durably, for example as an outbox message.</remarks>
    /// <param name="eventData">The event.</param>
    /// <param name="cancellationToken">The token of the dispatch.</param>
    /// <returns>A task that completes when the reaction has run.</returns>
    Task HandleAsync(TEvent eventData, CancellationToken cancellationToken);
}
