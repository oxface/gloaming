using System.Data.Common;

namespace Gloaming.Messaging;

/// <summary>Reads, redrives and discards the dead letters of one owning module's inbox.</summary>
/// <remarks>Authorize each invocation in consumer code. Each operation runs on the caller's open
/// transaction, which the caller commits.</remarks>
/// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
public interface IInboxDeadLetters<TStore>
{
    /// <summary>Reads one page of the dead letters of one subscription and producer, optionally
    /// filtered by failure code.</summary>
    /// <remarks>Orders by dead-letter time, then by the database's order of message IDs. A
    /// continuation is a position: it grants no authority and holds no snapshot.</remarks>
    /// <param name="transaction">The caller's open transaction.</param>
    /// <param name="subscriptionKey">The exact subscription.</param>
    /// <param name="producerKey">The exact producer.</param>
    /// <param name="query">Page size, code filter and continuation.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The page.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed.</exception>
    /// <exception cref="ArgumentException">A key is one that
    /// <see cref="MessagingStorageRules.AdmitKey"/> refuses, or the query's failure code or
    /// continuation is refused; nothing is read or written.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The query's page size is not from 1 through
    /// 100.</exception>
    /// <exception cref="InvalidOperationException">An ambient transaction is current or the
    /// transaction has ended.</exception>
    /// <exception cref="InvalidDataException">The stored message ID or receipt ID of a delivery on
    /// the page can't be read, which can happen only where the database stores it as
    /// text.</exception>
    Task<DeadLetterPage<InboxDeadLetter>> ListAsync(
        DbTransaction transaction,
        string subscriptionKey,
        string producerKey,
        DeadLetterQuery query,
        CancellationToken cancellationToken = default
    );

    /// <summary>Reads the metadata of one dead letter.</summary>
    /// <param name="transaction">The caller's open transaction.</param>
    /// <param name="subscriptionKey">The exact subscription.</param>
    /// <param name="producerKey">The exact producer.</param>
    /// <param name="messageId">The delivery's message ID.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The metadata, or null when the delivery is missing, not visible to the role or not
    /// an unprocessed dead letter.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed.</exception>
    /// <exception cref="ArgumentException">A key is one that
    /// <see cref="MessagingStorageRules.AdmitKey"/> refuses; nothing is read or written.</exception>
    /// <exception cref="InvalidOperationException">An ambient transaction is current or the
    /// transaction has ended.</exception>
    /// <exception cref="InvalidDataException">The delivery's stored receipt ID can't be read, which
    /// can happen only where the database stores it as text.</exception>
    Task<InboxDeadLetter?> GetAsync(
        DbTransaction transaction,
        string subscriptionKey,
        string producerKey,
        Guid messageId,
        CancellationToken cancellationToken = default
    );

    /// <summary>Makes one unprocessed dead letter eligible again, if it still has the given receipt
    /// and revision.</summary>
    /// <remarks>Keeps the total failure count and the complete envelope. The change takes effect
    /// when the caller commits; a lost commit response does not prove a rollback.</remarks>
    /// <param name="transaction">The caller's open transaction.</param>
    /// <param name="subscriptionKey">The exact subscription.</param>
    /// <param name="producerKey">The exact producer.</param>
    /// <param name="messageId">The delivery's message ID.</param>
    /// <param name="expectedReceiptId">The receipt generation the operator observed.</param>
    /// <param name="expectedRevision">The revision the operator observed.</param>
    /// <param name="cancellationToken">Cancels the redrive.</param>
    /// <returns>Whether the change was written in the transaction.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed; the driver's exception, if it threw one, is the inner exception. SQLite doesn't
    /// interrupt a wait for a lock: there this exception comes only when the lock is released or
    /// the command timeout passes, and the call has then written nothing. A call that gets the lock
    /// can also complete normally.</exception>
    /// <exception cref="ArgumentException">A key is one that
    /// <see cref="MessagingStorageRules.AdmitKey"/> refuses; nothing is read or written.</exception>
    /// <exception cref="InvalidOperationException">An ambient transaction is current or the
    /// transaction has ended.</exception>
    Task<DeadLetterRedriveResult> RedriveAsync(
        DbTransaction transaction,
        string subscriptionKey,
        string producerKey,
        Guid messageId,
        Guid expectedReceiptId,
        long expectedRevision,
        CancellationToken cancellationToken = default
    );

    /// <summary>Deletes one unprocessed dead letter, if it still has the given receipt and
    /// revision.</summary>
    /// <remarks>Intake recognizes a repeat by the stored row, so a later redelivery of a discarded
    /// message is queued again, with a new receipt. The deletion takes effect when the caller
    /// commits; a lost commit response does not prove a rollback.</remarks>
    /// <param name="transaction">The caller's open transaction.</param>
    /// <param name="subscriptionKey">The exact subscription.</param>
    /// <param name="producerKey">The exact producer.</param>
    /// <param name="messageId">The delivery's message ID.</param>
    /// <param name="expectedReceiptId">The receipt generation the operator observed.</param>
    /// <param name="expectedRevision">The revision the operator observed.</param>
    /// <param name="cancellationToken">Cancels the discard.</param>
    /// <returns>Whether the row was deleted in the transaction.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed; the driver's exception, if it threw one, is the inner exception. SQLite doesn't
    /// interrupt a wait for a lock: there this exception comes only when the lock is released or
    /// the command timeout passes, and the call has then written nothing. A call that gets the lock
    /// can also complete normally.</exception>
    /// <exception cref="ArgumentException">A key is one that
    /// <see cref="MessagingStorageRules.AdmitKey"/> refuses; nothing is read or written.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="messageId"/> or
    /// <paramref name="expectedReceiptId"/> is empty, or <paramref name="expectedRevision"/> is
    /// negative; nothing is read or written.</exception>
    /// <exception cref="InvalidOperationException">An ambient transaction is current or the
    /// transaction has ended.</exception>
    /// <exception cref="NotSupportedException">The implementation doesn't override this member. The
    /// stores of Gloaming's database packages do.</exception>
    Task<DeadLetterDiscardResult> DiscardAsync(
        DbTransaction transaction,
        string subscriptionKey,
        string producerKey,
        Guid messageId,
        Guid expectedReceiptId,
        long expectedRevision,
        CancellationToken cancellationToken = default
    ) =>
        throw new NotSupportedException(
            "This inbox dead-letter store does not support discarding."
        );
}
