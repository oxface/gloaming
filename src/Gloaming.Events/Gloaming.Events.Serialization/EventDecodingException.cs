namespace Gloaming.Events.Serialization;

/// <summary>A stored event could not be decoded.</summary>
/// <remarks>It names no stream and holds no payload. The inner exception, where there is one, can
/// quote a fragment of the payload.</remarks>
public sealed class EventDecodingException : Exception
{
    /// <summary>Reports an event that could not be decoded, without its payload.</summary>
    /// <param name="eventName">The stored event name that was decoded.</param>
    /// <param name="schemaVersion">The stored schema version that was decoded.</param>
    /// <param name="reason">Why decoding failed.</param>
    /// <param name="innerException">The error from <c>System.Text.Json</c> or from the upcaster,
    /// which can quote a fragment of the payload, or null when there was none.</param>
    public EventDecodingException(
        string eventName,
        int schemaVersion,
        EventDecodingFailure reason,
        Exception? innerException = null
    )
        : base("The event could not be decoded.", innerException)
    {
        EventName = eventName;
        SchemaVersion = schemaVersion;
        Reason = reason;
    }

    /// <summary>The stored event name that was decoded.</summary>
    public string EventName { get; }

    /// <summary>The stored schema version that was decoded.</summary>
    public int SchemaVersion { get; }

    /// <summary>Why decoding failed.</summary>
    public EventDecodingFailure Reason { get; }
}
