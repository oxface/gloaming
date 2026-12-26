namespace Gloaming.EventSourcing;

/// <summary>An aggregate as an event store sees it: its identity, versions and the events not yet
/// appended.</summary>
/// <typeparam name="TEvent">The type that its events share.</typeparam>
public interface IEventSourcedAggregate<out TEvent>
    where TEvent : class
{
    /// <summary>The ID of the aggregate and of its stream.</summary>
    Guid Id { get; }

    /// <summary>The stream version that the aggregate was loaded at, which accepted events do not
    /// advance.</summary>
    long ExpectedVersion { get; }

    /// <summary>The loaded version plus the number of pending events.</summary>
    long Version { get; }

    /// <summary>The events accepted since the aggregate was loaded, in order.</summary>
    /// <remarks>Reading them or appending them does not clear them.</remarks>
    IReadOnlyList<TEvent> PendingEvents { get; }
}
