namespace Gloaming.Messaging;

/// <summary>Outcome of one processing step; an exception means no outcome is known, and cancellation throws.</summary>
public enum InboxProcessingResult
{
    /// <summary>No eligible unlocked row was found; this is not a globally empty backlog.</summary>
    NoWork = 1,

    /// <summary>Handler effects and inbox completion are written in the caller's transaction; business
    /// refusal can also be handled work.</summary>
    Processed = 2,

    /// <summary>Processing failed and the failure was recorded under the retained lock in the caller's
    /// transaction. For a handler or completion failure, local effects rolled back to the savepoint and
    /// the policy's delayed retry or dead letter (by default, retry after the configured delay) is
    /// written. An envelope that could not be rebuilt ran no handler and is dead-lettered with
    /// <see cref="MessagingFailureCodes.MaterializationFailed"/>, without consulting a policy.</summary>
    FailureRecorded = 3,
}
