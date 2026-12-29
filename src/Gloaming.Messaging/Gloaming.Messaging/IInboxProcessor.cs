using System.Data.Common;

namespace Gloaming.Messaging;

/// <summary>Processes deliveries from one owning module's inbox, one after another, inside the
/// caller's transaction.</summary>
/// <typeparam name="TStore">The key naming the module's inbox registration, such as its EF context
/// type. It is never resolved to a store.</typeparam>
public interface IInboxProcessor<TStore>
{
    /// <summary>Locks up to <paramref name="batchSize"/> eligible deliveries, then invokes the
    /// handler for each in turn and records its completion or failure.</summary>
    /// <remarks>
    /// <para>
    /// Pass an open transaction with no ambient transaction, at the isolation the storage package
    /// requires (ReadCommitted on PostgreSQL and SQL Server). Commit it when a result returns,
    /// which makes all outcomes durable at once. Roll it back when the step throws: no outcome is
    /// then known, and every delivery is eligible again and charged nothing. An exception is not
    /// logged; the caller logs it.
    /// </para>
    /// <para>
    /// The handler's local effects run after a savepoint of their delivery. A handler failure rolls
    /// back to that savepoint and records the failure under the delivery's lock; the other
    /// deliveries keep their effects. A delivery whose stored values no longer form an envelope is
    /// dead-lettered without running the handler and also counts as a recorded failure. A database
    /// failure while reading the deliveries records nothing and throws.
    /// </para>
    /// <para>
    /// The deliveries are taken in queue order, a preference and not a promise, and each runs at
    /// most once in a step, also when its failure allows a retry at once.
    /// </para>
    /// <para>
    /// The same handler instance gets all of them, in one scope and one transaction, so it must
    /// keep nothing from one for the next. Use 1 when the handler establishes something for its
    /// scope or its transaction, such as the tenant or the actor: it is still set for the next
    /// delivery, and a tenant or actor context can't be initialized twice.
    /// </para>
    /// <para>
    /// Every delivery and every row that a handler changes stays locked until the caller's
    /// transaction ends, so a step holds locks for as long as all its handlers take. Use 1 to
    /// process one delivery in each transaction, and start with a small size, such as 10, for
    /// several.
    /// </para>
    /// <para>
    /// The token governs selection and the handlers; rollback to the savepoint, accounting and
    /// completion ignore it once a handler's outcome is known. It is also read between two
    /// handlers: a cancellation there ends the step with the outcomes it has, and the deliveries
    /// left stay eligible.
    /// </para>
    /// <para>
    /// An exception of the host's logger or of a telemetry listener doesn't change what the step
    /// returns or throws, because a rollback would remove the recorded outcomes. The step logs it.
    /// A listener that throws before a handler starts keeps that delivery from its handler: it is
    /// charged nothing, and the step goes on with the next. The step then logs the exception, or
    /// throws it when no delivery has an outcome. For a size above 1 the step also has a span and a
    /// measurement of its own; a listener that throws as they start prevents every handler, and the
    /// step throws that exception.
    /// </para>
    /// </remarks>
    /// <param name="transaction">The caller's open transaction.</param>
    /// <param name="subscriptionKey">The receiver's stable processing registration.</param>
    /// <param name="handler">The handler for this subscription.</param>
    /// <param name="batchSize">The most deliveries to lock, from 1 through
    /// <see cref="MessagingStorageRules.MaxProcessingBatchSize"/>.</param>
    /// <param name="cancellationToken">Governs selection and the handlers.</param>
    /// <returns>How many deliveries have each outcome that the caller's commit makes durable; none
    /// when no eligible, unlocked delivery was found.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled during the selection,
    /// before any delivery had an outcome, or while a delivery was handled. When the handler then
    /// threw a cancellation with another token, or an exception that has a
    /// <see cref="DbException"/> in it, that is the inner exception. No failure is
    /// recorded.</exception>
    /// <exception cref="ArgumentException">The subscription key is one that
    /// <see cref="MessagingStorageRules.AdmitKey"/> refuses; nothing is read or written.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="batchSize"/> is outside its
    /// limits; nothing is read or written.</exception>
    /// <exception cref="InvalidDataException">The stored ID of a delivery that the step would lock
    /// can't be read, which can happen only where the database stores it as text. Nothing is
    /// recorded, so every step that reaches that row throws until it is corrected or
    /// removed.</exception>
    /// <exception cref="InvalidOperationException">An ambient transaction is current, the
    /// transaction has ended, or its isolation is not the one the storage package requires; nothing
    /// is read or written.</exception>
    /// <exception cref="InboxFailureAccountingException">One delivery's handler, completion or
    /// envelope rebuild failed, and recording that failure was not confirmed. The exception names
    /// that delivery; roll the transaction back, which undoes the whole step.</exception>
    Task<InboxProcessingResult> ProcessAsync(
        DbTransaction transaction,
        string subscriptionKey,
        IInboxHandler<TStore> handler,
        int batchSize,
        CancellationToken cancellationToken = default
    );
}
