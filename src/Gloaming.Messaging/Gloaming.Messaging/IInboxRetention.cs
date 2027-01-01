using System.Data.Common;

namespace Gloaming.Messaging;

/// <summary>Deletes the processed deliveries of one owning module's inbox by age.</summary>
/// <remarks>The optional Hosting worker or a job of the application calls it; nothing else does. Each
/// call runs on the caller's open transaction. Authorize every invocation in consumer code.</remarks>
/// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
public interface IInboxRetention<TStore>
{
    /// <summary>Deletes at most one bounded batch of processed receipts in an exact subscription and
    /// producer lane, oldest first.</summary>
    /// <remarks>
    /// A cutoff in the future makes every processed receipt of the lane eligible. Pending and
    /// dead-lettered work is kept. A deleted delivery is no longer recognized as a duplicate: it can
    /// queue and execute again.
    /// The caller commits; deletion takes effect then. The database's permissions apply; EF query
    /// filters do not. Where the database locks rows, a batch skips those that it cannot lock
    /// immediately, so a result smaller than <paramref name="batchSize"/>, even zero, can leave
    /// eligible rows behind. Commit each batch and repeat while the batch is full. After a short
    /// batch, try again on the next scheduled run.
    /// </remarks>
    /// <param name="transaction">The caller's open transaction, at the isolation the storage package
    /// requires.</param>
    /// <param name="subscriptionKey">The exact subscription.</param>
    /// <param name="producerKey">The exact producer.</param>
    /// <param name="processedBefore">Deletes receipts processed before this instant.</param>
    /// <param name="batchSize">The most rows to delete, from 1 through
    /// <see cref="MessagingStorageRules.MaxRetentionBatchSize"/>.</param>
    /// <param name="cancellationToken">Cancels the deletion.</param>
    /// <returns>The number of rows deleted in the transaction.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The batch size is out of range; nothing is
    /// deleted.</exception>
    /// <exception cref="ArgumentException">A key is one that
    /// <see cref="MessagingStorageRules.AdmitKey"/> refuses; nothing is read or written.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed; the driver's exception, if it threw one, is the inner exception. SQLite doesn't
    /// interrupt a wait for a lock: there this exception comes only when the lock is released or
    /// the command timeout passes, and the call has then written nothing. A call that gets the lock
    /// can also complete normally.</exception>
    /// <exception cref="InvalidOperationException">An ambient transaction is current, the
    /// transaction has ended, or its isolation is not the one the storage package
    /// requires.</exception>
    Task<int> DeleteProcessedBatchAsync(
        DbTransaction transaction,
        string subscriptionKey,
        string producerKey,
        DateTimeOffset processedBefore,
        int batchSize,
        CancellationToken cancellationToken = default
    );
}
