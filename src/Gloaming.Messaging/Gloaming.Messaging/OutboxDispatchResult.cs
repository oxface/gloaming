namespace Gloaming.Messaging;

/// <summary>Durable outcome of one dispatch attempt; an exception means no outcome is known.</summary>
public enum OutboxDispatchResult
{
    /// <summary>No currently claimable row was found; delayed, leased or locked work may still exist.</summary>
    NoWork = 1,

    /// <summary>The publisher accepted the message and the outbox completion committed.</summary>
    Published = 2,

    /// <summary>The row no longer carried this claim's lease token when the attempt went to record its
    /// outcome, normally because a successor claimed it. The row is unchanged by this attempt, and the
    /// publisher may have accepted the message.</summary>
    ClaimLost = 3,

    /// <summary>Publication or envelope rebuild failed and the failure was recorded under the claim's fence:
    /// the policy's delayed retry or dead letter is committed.</summary>
    FailureRecorded = 4,
}
