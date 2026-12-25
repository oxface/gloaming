using System.Data.Common;

namespace Gloaming.Messaging;

/// <summary>Dispatches retained outgoing work from one owning module's outbox.</summary>
/// <typeparam name="TStore">The key naming the module's outbox registration, such as its EF context
/// type. It is never resolved to a store.</typeparam>
public interface IOutboxDispatcher<TStore>
{
    /// <summary>Claims at most one committed message, publishes outside its claim transaction, then completes.</summary>
    /// <remarks>
    /// The dispatcher begins its own short transactions on <paramref name="connection"/>: the claim,
    /// then completion or failure accounting. Pass an open connection with no transaction on it; the
    /// dispatcher never opens, closes or disposes it.
    /// A result is a durable outcome; an exception means no durable outcome is known.
    /// A publisher exception, or a publication past three quarters of the lease, is recorded under the
    /// claim's fence and returns FailureRecorded, or ClaimLost when a successor had claimed the row.
    /// The fence is the claim's lease token: an expired lease that no successor claimed still records
    /// the outcome.
    /// Envelope rebuild failures are fenced and dead-lettered without invoking the publisher or its policy,
    /// and also return FailureRecorded.
    /// Unconfirmed completion after normal publication return throws OutboxCompletionException.
    /// Its InnerException preserves the original error. The token governs the claim and the publisher;
    /// completion and failure accounting ignore it once the publisher has returned or thrown.
    /// Rebuild or publisher exceptions whose failure accounting is unconfirmed throw OutboxFailureAccountingException.
    /// Claim and other storage failures propagate.
    /// An exception is not logged; the caller logs it.
    /// </remarks>
    /// <param name="connection">An open connection to the outbox's database with no transaction on it.</param>
    /// <param name="cancellationToken">Governs the claim and the publisher.</param>
    /// <returns>The durable outcome of this attempt.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled during the claim or the
    /// publication, also when the publisher then threw an exception that has a
    /// <see cref="DbException"/> in it, which is the inner exception. No failure is recorded; a claim
    /// already committed expires.</exception>
    /// <exception cref="InvalidOperationException">An ambient transaction is current, or the connection
    /// is not open or already has a transaction; nothing is claimed. For a transaction begun as SQL text,
    /// SQLite throws the driver's own exception instead.</exception>
    /// <exception cref="InvalidDataException">The stored ID of the next message can't be read,
    /// which can happen only where the database stores it as text. Nothing is recorded, so every
    /// call throws until that row is corrected or removed.</exception>
    Task<OutboxDispatchResult> DispatchNextAsync(
        DbConnection connection,
        CancellationToken cancellationToken = default
    );
}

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
