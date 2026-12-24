namespace Gloaming.Events.Serialization;

/// <summary>A codec failure; the consumer attaches stream context and chooses failure policy.</summary>
public sealed class EventDecodingException : Exception
{
    /// <summary>Reports an event that could not be decoded, without its payload.</summary>
    /// <param name="eventName">The durable event alias supplied for decoding.</param>
    /// <param name="schemaVersion">The durable schema version supplied for decoding.</param>
    /// <param name="reason">Why decoding failed.</param>
    /// <param name="innerException">
    /// The native decoding or upcasting error, which can quote a fragment of the payload, or null
    /// when there was none.
    /// </param>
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

    /// <summary>The durable event alias supplied for decoding.</summary>
    public string EventName { get; }

    /// <summary>The durable schema version supplied for decoding.</summary>
    public int SchemaVersion { get; }

    /// <summary>Whether no supported identity/path exists or the payload cannot be decoded.</summary>
    public EventDecodingFailure Reason { get; }
}
