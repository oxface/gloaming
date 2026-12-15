using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.EntityFrameworkCore;

/// <summary>One local processing attempt, owning its native save/completion/commit.</summary>
/// <remarks>Use a fresh scope/context per attempt; business concurrency remains consumer-owned.</remarks>
public interface IInboxProcessor<TDbContext>
    where TDbContext : DbContext
{
    /// <summary>Locks one eligible delivery, invokes its handler and commits local effects with completion.</summary>
    /// <remarks>A result is a durable outcome; an exception means no durable outcome is known. A handler,
    /// save or completion failure, or an unreadable retained envelope, is recorded under the retained lock and
    /// returns FailureRecorded. The token governs selection, the handler and its save; rollback, accounting,
    /// completion and commit ignore it once the handler's outcome is known.</remarks>
    Task<InboxProcessingResult> ProcessNextAsync(
        string subscriptionKey,
        CancellationToken cancellationToken = default
    );
}

/// <summary>Durable processing outcome; an exception means no outcome is known, and cancellation throws.</summary>
public enum InboxProcessingResult
{
    /// <summary>No eligible unlocked row was found; this is not a globally empty backlog.</summary>
    NoWork = 1,

    /// <summary>Handler effects and inbox completion committed; business refusal can also be handled work.</summary>
    Processed = 2,

    /// <summary>Processing failed, local effects rolled back, and the failure was recorded under the retained
    /// lock: the policy's delayed retry or dead letter is committed, or, for an envelope that could not
    /// be rebuilt, a dead letter with <see cref="MessagingFailureCodes.MaterializationFailed"/>.</summary>
    FailureRecorded = 3,
}
