namespace Gloaming.Messaging.RabbitMQ;

/// <summary>The part of a RabbitMQ delivery that is not a valid message envelope.</summary>
public enum RabbitMqEnvelopeFailure
{
    /// <summary>The message ID is missing, is not a GUID or is the empty GUID.</summary>
    InvalidMessageId = 1,

    /// <summary>
    /// The producer header is not the expected key: it is missing, names another producer, or is
    /// not UTF-8 text.
    /// </summary>
    UnexpectedProducer = 2,

    /// <summary>The schema version header is missing or is not a positive AMQP 32-bit integer.</summary>
    InvalidSchemaVersion = 3,

    /// <summary>
    /// The message name is missing, or the name, the tenant key, the correlation ID or the causation
    /// ID is not text that <see cref="IncomingMessage"/> admits. A tenant key or causation ID that
    /// is not UTF-8 text counts here; the producer header never does.
    /// </summary>
    InvalidText = 4,

    /// <summary>The body is not a JSON value that <see cref="IncomingMessage"/> admits.</summary>
    InvalidPayload = 5,
}
