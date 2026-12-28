namespace Gloaming.Messaging;

/// <summary>A dispatcher began to commit a claim and got no acknowledgment, so the messages that the
/// claim selected may or may not be claimed.</summary>
/// <remarks>
/// Nothing was published, and nothing needs repair: a claim that was written expires with its lease,
/// and its messages are claimed again. Dispatch again after a pause. The
/// <see cref="Exception.InnerException"/> is what the commit threw. The caller's cancellation is not a
/// cause: it no longer applies once the commit begins.
/// </remarks>
public sealed class OutboxClaimNotConfirmedException : Exception
{
    /// <summary>Reports a claim whose commit began and was not acknowledged.</summary>
    /// <param name="messageIds">The messages that the claim selected, in claim order, empty when it
    /// found none. The exception keeps a copy.</param>
    /// <param name="commitFailure">The exception the commit threw.</param>
    /// <exception cref="ArgumentNullException"><paramref name="messageIds"/> is null.</exception>
    public OutboxClaimNotConfirmedException(IReadOnlyList<Guid> messageIds, Exception commitFailure)
        : base(
            "The commit of an outbox claim was not confirmed. Nothing was published; a claim that was written expires with its lease.",
            commitFailure
        )
    {
        ArgumentNullException.ThrowIfNull(messageIds);

        MessageIds = [.. messageIds];
    }

    /// <summary>The messages that the claim selected, in claim order, empty when it found
    /// none.</summary>
    public IReadOnlyList<Guid> MessageIds { get; }
}
