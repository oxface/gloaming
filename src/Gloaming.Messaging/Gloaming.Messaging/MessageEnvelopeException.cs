namespace Gloaming.Messaging;

/// <summary>A received delivery that is not a valid message envelope; receiving it again cannot succeed.</summary>
/// <remarks>The transport packages' mappings throw it, so a receiver handles every broker alike.</remarks>
public sealed class MessageEnvelopeException : Exception
{
    /// <summary>Reports a delivery that could not be read.</summary>
    /// <remarks><see cref="Exception.Message"/> carries no value of the delivery.</remarks>
    /// <param name="reason">Which part of the envelope is invalid.</param>
    /// <param name="innerException">
    /// The error of the refused value, which can quote a fragment of it, or null when there was none.
    /// </param>
    public MessageEnvelopeException(MessageEnvelopeFailure reason, Exception? innerException = null)
        : base($"The delivery is not a valid message envelope: {reason}.", innerException) =>
        Reason = reason;

    /// <summary>Which part of the envelope is invalid.</summary>
    public MessageEnvelopeFailure Reason { get; }
}
