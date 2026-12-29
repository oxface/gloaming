namespace Gloaming.Messaging;

/// <summary>How many messages of one dispatch have each durable outcome.</summary>
/// <remarks>An exception reports no result. A message whose failure is recorded carries the delayed
/// retry or the dead letter that was decided for it.</remarks>
/// <param name="Published">Messages that the publisher accepted and whose completion
/// committed.</param>
/// <param name="FailuresRecorded">Messages whose publication or envelope rebuild failed and whose
/// failure is committed, as a delayed retry or a dead letter.</param>
/// <param name="ClaimsLost">Messages that no longer carried the claim's lease token when their
/// outcome was to be recorded, so the dispatch changed nothing of theirs. Normally another claim
/// replaced the token. The publisher may have accepted the message.</param>
public sealed record OutboxDispatchResult(int Published, int FailuresRecorded, int ClaimsLost)
{
    /// <summary>All messages with an outcome; 0 in a returned result means that no message could be
    /// claimed, and delayed, leased or locked ones may still exist.</summary>
    public int Claimed => Published + FailuresRecorded + ClaimsLost;
}
