namespace Gloaming.EventReactions;

/// <summary>An in-memory buffer of events that wait for a dispatch.</summary>
/// <remarks>It is not durable storage and not thread-safe: use it for one operation at a
/// time.</remarks>
public sealed class PendingEvents : IEventSink
{
    private static long _nextSequence;
    private readonly List<Occurrence> _pending = [];

    /// <summary>The number of events that no dispatch has taken yet.</summary>
    public int Count => _pending.Count;

    /// <summary>Adds an event to the buffer without running any reaction.</summary>
    /// <remarks>Equal events are each kept.</remarks>
    /// <param name="eventData">The event.</param>
    public void Raise(object eventData)
    {
        ArgumentNullException.ThrowIfNull(eventData);

        // One process-wide sequence orders events across every buffer, so aggregates need no
        // operation infrastructure. It is neither persisted nor exposed.
        _pending.Add(new(Interlocked.Increment(ref _nextSequence), eventData));
    }

    internal Occurrence[] TakeAll()
    {
        var events = _pending.ToArray();
        _pending.Clear();
        return events;
    }

    internal readonly record struct Occurrence(long Sequence, object Event);
}
