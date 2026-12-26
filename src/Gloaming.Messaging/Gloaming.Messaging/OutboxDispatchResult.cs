namespace Gloaming.Messaging;

/// <summary>The outcome of one dispatch attempt.</summary>
/// <remarks>An exception means no outcome is known.</remarks>
public enum OutboxDispatchResult
{
    /// <summary>No row could be claimed; delayed, leased or locked work may still exist.</summary>
    NoWork = 1,

    /// <summary>The publisher accepted the message and the outbox completion committed.</summary>
    Published = 2,

    /// <summary>The row no longer carried this claim's lease token when the outcome was to be
    /// recorded, so this attempt changed nothing.</summary>
    /// <remarks>Normally another claim replaced the token. The publisher may have accepted the
    /// message.</remarks>
    ClaimLost = 3,

    /// <summary>Publication or envelope rebuild failed and the failure is committed.</summary>
    /// <remarks>The row carries the delayed retry or dead letter that was decided for it.</remarks>
    FailureRecorded = 4,
}
