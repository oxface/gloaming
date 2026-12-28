namespace Gloaming.Messaging;

/// <summary>How many messages of one batch have each durable outcome.</summary>
/// <remarks>The counts mean what the values of <see cref="OutboxDispatchResult"/> mean for one
/// message.</remarks>
/// <param name="Published">Messages that the publisher accepted and whose completion
/// committed.</param>
/// <param name="FailuresRecorded">Messages whose publication or envelope rebuild failed and whose
/// failure is committed, as a delayed retry or a dead letter.</param>
/// <param name="ClaimsLost">Messages that no longer carried the batch's lease token when their
/// outcome was to be recorded, so the batch changed nothing of theirs.</param>
public sealed record OutboxBatchResult(int Published, int FailuresRecorded, int ClaimsLost)
{
    /// <summary>All messages with an outcome; 0 in a returned result means that no message could be
    /// claimed.</summary>
    public int Claimed => Published + FailuresRecorded + ClaimsLost;
}
