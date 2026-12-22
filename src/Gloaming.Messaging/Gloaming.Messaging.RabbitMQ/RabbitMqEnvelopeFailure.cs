namespace Gloaming.Messaging.RabbitMQ;

/// <summary>The part of a RabbitMQ delivery that is not a valid message envelope.</summary>
public enum RabbitMqEnvelopeFailure
{
    /// <summary>The message ID is missing, is not a GUID or is the empty GUID.</summary>
    InvalidMessageId = 1,

    /// <summary>The producer header is missing or names another producer than the expected one.</summary>
    UnexpectedProducer = 2,

    /// <summary>The schema version header is missing or is not a positive AMQP 32-bit integer.</summary>
    InvalidSchemaVersion = 3,

    /// <summary>
    /// The message name is missing, or the name, the tenant key, the correlation ID or the causation
    /// ID is not text that <see cref="IncomingMessage"/> admits.
    /// </summary>
    InvalidText = 4,

    /// <summary>The body is not a JSON value that <see cref="IncomingMessage"/> admits.</summary>
    InvalidPayload = 5,
}
