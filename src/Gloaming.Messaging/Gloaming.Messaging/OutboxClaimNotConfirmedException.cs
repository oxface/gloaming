namespace Gloaming.Messaging;

/// <summary>A dispatcher began to commit a claim and got no acknowledgment, so the message may or may
/// not be claimed.</summary>
/// <remarks>
/// Nothing was published, and nothing needs repair: a claim that was written expires with its lease,
/// and the message is claimed again. Dispatch again after a pause. The
/// <see cref="Exception.InnerException"/> is what the commit threw. The caller's cancellation is not a
/// cause: it no longer applies once the commit begins.
/// </remarks>
public sealed class OutboxClaimNotConfirmedException : Exception
{
    /// <summary>Reports a claim whose commit began and was not acknowledged.</summary>
    /// <param name="messageId">The message that the claim selected, or null when it found
    /// none.</param>
    /// <param name="commitFailure">The exception the commit threw.</param>
    public OutboxClaimNotConfirmedException(Guid? messageId, Exception commitFailure)
        : base(
            "The commit of an outbox claim was not confirmed. Nothing was published; a claim that was written expires with its lease.",
            commitFailure
        ) => MessageId = messageId;

    /// <summary>The message that the claim selected, or null when it found none.</summary>
    public Guid? MessageId { get; }
}
