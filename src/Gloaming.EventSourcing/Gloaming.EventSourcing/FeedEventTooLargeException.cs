namespace Gloaming.EventSourcing;

/// <summary>The first event after the cursor is larger than the read's byte limit.</summary>
/// <remarks>The read returns no page, so the cursor has not moved.</remarks>
public sealed class FeedEventTooLargeException : InvalidOperationException
{
    /// <summary>Reports the event that does not fit the read's byte limit.</summary>
    /// <param name="position">The event's feed position.</param>
    /// <param name="source">The name of the event's source.</param>
    /// <param name="eventKey">The event's complete key as the database's JSON text.</param>
    /// <param name="bytes">The UTF-8 length of the event's stored envelope.</param>
    public FeedEventTooLargeException(long position, string source, string eventKey, long bytes)
        : base($"Feed event at position {position} in {source} requires {bytes} JSON bytes.")
    {
        Position = position;
        SourceName = source;
        EventKey = eventKey;
        Bytes = bytes;
    }

    /// <summary>The event's feed position.</summary>
    public long Position { get; }

    /// <summary>The name of the event's source.</summary>
    public string SourceName { get; }

    /// <summary>The event's complete key as the database's JSON text.</summary>
    public string EventKey { get; }

    /// <summary>The UTF-8 length of the event's stored envelope, which a byte limit must reach to
    /// read it.</summary>
    public long Bytes { get; }
}
