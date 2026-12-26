namespace Gloaming.Messaging;

/// <summary>The outcome of one processing step.</summary>
/// <remarks>An exception means no outcome is known; cancellation throws.</remarks>
public enum InboxProcessingResult
{
    /// <summary>No eligible, unlocked delivery was found; the backlog need not be empty.</summary>
    NoWork = 1,

    /// <summary>The handler's effects and the completion are written in the caller's
    /// transaction.</summary>
    /// <remarks>A business refusal can also be handled work.</remarks>
    Processed = 2,

    /// <summary>Processing failed and the failure is recorded in the caller's
    /// transaction.</summary>
    /// <remarks>After a handler or completion failure, the local effects are rolled back to the
    /// savepoint and the failure policy's delayed retry or dead letter is written; without a policy
    /// the retry follows the configured delay. A delivery whose envelope could not be rebuilt ran
    /// no handler and is dead-lettered with
    /// <see cref="MessagingFailureCodes.MaterializationFailed"/>.</remarks>
    FailureRecorded = 3,
}
