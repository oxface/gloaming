namespace Gloaming.EventReactions;

/// <summary>One consumer-selected asynchronous reaction to an exact event type.</summary>
public interface IEventReaction<in TEvent>
    where TEvent : notnull
{
    /// <summary>Handles one captured occurrence inside the caller-owned operation and transaction; external effects need durable handoff.</summary>
    Task HandleAsync(TEvent fact, CancellationToken cancellationToken);
}
