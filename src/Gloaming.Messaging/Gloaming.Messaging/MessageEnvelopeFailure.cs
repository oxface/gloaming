namespace Gloaming.Messaging;

/// <summary>The part of a received delivery that is not valid in a message envelope.</summary>
/// <remarks>
/// The README of each transport package says which header or property carries a part, and in which
/// form. A part that arrives twice, or in bytes that are not text, is invalid under its own reason.
/// </remarks>
public enum MessageEnvelopeFailure
{
    /// <summary>The message ID is missing, is not a GUID or is the empty GUID.</summary>
    InvalidMessageId = 1,

    /// <summary>The producer key is missing, unreadable or not the one that the receiver expects.</summary>
    UnexpectedProducer = 2,

    /// <summary>The schema version is missing or is not a positive 32-bit integer.</summary>
    InvalidSchemaVersion = 3,

    /// <summary>
    /// The message name is missing, or the name, the tenant key, the correlation ID or the causation
    /// ID is not text that <see cref="IncomingMessage"/> admits.
    /// </summary>
    InvalidText = 4,

    /// <summary>The payload is missing or is not JSON that <see cref="IncomingMessage"/> admits.</summary>
    InvalidPayload = 5,
}
