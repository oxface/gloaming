using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.EntityFrameworkCore;

/// <summary>Dispatches retained outgoing work from one owning module's context.</summary>
/// <typeparam name="TDbContext">The typed context identifying this module's outbox.</typeparam>
public interface IOutboxDispatcher<TDbContext>
    where TDbContext : DbContext
{
    /// <summary>Claims at most one committed message, publishes outside its claim transaction, then completes.</summary>
    /// <remarks>
    /// Use an independent context without pending business changes or an existing transaction.
    /// A result is a durable outcome; an exception means no durable outcome is known.
    /// A publisher exception, or a publication past three quarters of the lease, is recorded under the
    /// claim's fence and returns FailureRecorded, or ClaimLost when the lease had already ended.
    /// Envelope rebuild failures are fenced and dead-lettered without invoking the publisher or its policy,
    /// and also return FailureRecorded.
    /// Unconfirmed completion after normal publication return throws OutboxCompletionException.
    /// Its InnerException preserves the original error. The token governs the claim and the publisher;
    /// completion and failure accounting ignore it once the publisher has returned or thrown.
    /// Rebuild or publisher exceptions whose failure accounting is unconfirmed throw OutboxFailureAccountingException.
    /// Claim and other storage failures propagate.
    /// </remarks>
    Task<OutboxDispatchResult> DispatchNextAsync(CancellationToken cancellationToken = default);
}

/// <summary>Durable outcome of one dispatch attempt; an exception means no outcome is known.</summary>
public enum OutboxDispatchResult
{
    /// <summary>No currently claimable row was found; delayed, leased or locked work may still exist.</summary>
    NoWork = 1,

    /// <summary>The publisher accepted the message and the outbox completion committed.</summary>
    Published = 2,

    /// <summary>The lease expired or changed before this attempt's outcome could be recorded. The row is
    /// unchanged by this attempt, and the publisher may have accepted the message.</summary>
    ClaimLost = 3,

    /// <summary>Publication or envelope rebuild failed and the failure was recorded under the claim's fence:
    /// the policy's delayed retry or dead letter is committed.</summary>
    FailureRecorded = 4,
}
