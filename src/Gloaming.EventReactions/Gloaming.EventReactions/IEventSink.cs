namespace Gloaming.EventReactions;

/// <summary>Records events for a later dispatch to react to.</summary>
public interface IEventSink
{
    /// <summary>Records one event without running any reaction.</summary>
    /// <param name="eventData">The event.</param>
    void Raise(object eventData);
}
