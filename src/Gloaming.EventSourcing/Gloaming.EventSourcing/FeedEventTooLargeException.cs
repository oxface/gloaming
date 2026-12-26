namespace Gloaming.EventSourcing;

/// <summary>The first retained event exceeds this read's byte bound; no progress was made.</summary>
public sealed class FeedEventTooLargeException : InvalidOperationException
{
    /// <summary>Reports the event that does not fit the read's byte bound.</summary>
    /// <param name="position">Retained feed position.</param>
    /// <param name="source">Retained source identity.</param>
    /// <param name="eventKey">Complete retained event key as the database's JSON text.</param>
    /// <param name="bytes">Stored envelope bytes the event requires.</param>
    public FeedEventTooLargeException(long position, string source, string eventKey, long bytes)
        : base($"Feed event at position {position} in {source} requires {bytes} JSON bytes.")
    {
        Position = position;
        SourceName = source;
        EventKey = eventKey;
        Bytes = bytes;
    }

    /// <summary>Retained feed position.</summary>
    public long Position { get; }

    /// <summary>Retained source identity.</summary>
    public string SourceName { get; }

    /// <summary>Complete retained event key as the database's JSON text.</summary>
    public string EventKey { get; }

    /// <summary>Stored envelope bytes the event requires.</summary>
    public long Bytes { get; }
}
