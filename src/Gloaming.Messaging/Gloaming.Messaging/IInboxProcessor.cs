using System.Data.Common;

namespace Gloaming.Messaging;

/// <summary>One local processing step inside the caller's transaction. The caller commits.</summary>
/// <typeparam name="TStore">The key naming the module's inbox registration, such as its EF context
/// type. It is never resolved to a store.</typeparam>
public interface IInboxProcessor<TStore>
{
    /// <summary>Locks one eligible delivery, invokes the handler and records completion or failure.</summary>
    /// <remarks>
    /// Pass an open transaction with no ambient transaction, at the isolation the storage package
    /// requires (ReadCommitted on PostgreSQL and SQL Server); commit it when a result returns, and
    /// roll it back when the step throws. A result is the outcome the commit makes durable;
    /// an exception means no outcome is known. The handler's local effects run after a savepoint. A
    /// handler failure rolls back to that savepoint and records the failure under the retained lock,
    /// returning FailureRecorded; an unreadable retained envelope is dead-lettered without running the
    /// handler and also returns FailureRecorded. A provider failure while reading the delivery records
    /// nothing and throws. When recording a failure is not confirmed, InboxFailureAccountingException is
    /// thrown. The token governs selection and the handler; rollback to the savepoint, accounting and
    /// completion ignore it once the handler's outcome is known.
    /// An exception is not logged; the caller logs it.
    /// </remarks>
    /// <param name="transaction">The caller's open transaction.</param>
    /// <param name="subscriptionKey">The receiver's stable processing registration.</param>
    /// <param name="handler">The handler for this subscription.</param>
    /// <param name="cancellationToken">Governs selection and the handler.</param>
    /// <returns>The outcome the caller's commit makes durable.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled during the selection or the
    /// handler, also when the handler then threw an exception that has a <see cref="DbException"/> in
    /// it, which is the inner exception. No failure is recorded.</exception>
    /// <exception cref="ArgumentException">The subscription key is one that
    /// <see cref="MessagingStorageRules.AdmitKey"/> refuses; nothing is read or written.</exception>
    /// <exception cref="InvalidDataException">The stored ID of the subscription's next delivery
    /// can't be read, which can happen only where the database stores it as text. Nothing is
    /// recorded, so every step throws until that row is corrected or removed.</exception>
    Task<InboxProcessingResult> ProcessNextAsync(
        DbTransaction transaction,
        string subscriptionKey,
        IInboxHandler<TStore> handler,
        CancellationToken cancellationToken = default
    );
}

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
