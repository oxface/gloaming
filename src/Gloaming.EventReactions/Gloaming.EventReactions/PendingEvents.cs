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
    /// <param name="fact">The event.</param>
    /// <exception cref="InvalidOperationException">The process has raised more events than its
    /// sequence can number.</exception>
    public void Raise(object fact)
    {
        ArgumentNullException.ThrowIfNull(fact);

        // One process-wide sequence orders events across every buffer, so aggregates need no
        // operation infrastructure. It is neither persisted nor exposed.
        long sequence = Interlocked.Increment(ref _nextSequence);
        if (sequence <= 0)
            throw new InvalidOperationException("The domain-event capture sequence is exhausted.");

        _pending.Add(new(sequence, fact));
    }

    internal Occurrence[] TakeAll()
    {
        var events = _pending.ToArray();
        _pending.Clear();
        return events;
    }

    internal readonly record struct Occurrence(long Sequence, object Fact);
}
