namespace Gloaming.Messaging.RabbitMQ;

/// <summary>A RabbitMQ delivery that is not a valid message envelope; receiving it again cannot succeed.</summary>
public sealed class RabbitMqEnvelopeException : Exception
{
    /// <summary>Reports a delivery that could not be read, without its content.</summary>
    /// <param name="reason">Which part of the delivery is invalid.</param>
    /// <param name="innerException">The error of the refused value, or null when there was none.</param>
    public RabbitMqEnvelopeException(
        RabbitMqEnvelopeFailure reason,
        Exception? innerException = null
    )
        : base($"The RabbitMQ delivery is not a valid envelope: {reason}.", innerException) =>
        Reason = reason;

    /// <summary>Which part of the delivery is invalid.</summary>
    public RabbitMqEnvelopeFailure Reason { get; }
}
