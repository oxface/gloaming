namespace Gloaming.Events.Serialization;

/// <summary>Why an event could not be decoded.</summary>
public enum EventDecodingFailure
{
    /// <summary>No registration or upcaster has the event name and schema version.</summary>
    UnknownEvent = 1,

    /// <summary>The payload cannot be upcast or deserialized into the registered event
    /// type.</summary>
    InvalidPayload = 2,
}
