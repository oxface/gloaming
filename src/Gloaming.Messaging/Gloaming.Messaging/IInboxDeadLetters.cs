using System.Data.Common;

namespace Gloaming.Messaging;

/// <summary>Bounded metadata inspection and identity-preserving retry of retained inbox dead letters.</summary>
/// <remarks>Authorize each invocation in consumer code. Each operation runs on the caller's open
/// transaction, which the caller commits.</remarks>
/// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
public interface IInboxDeadLetters<TStore>
{
    /// <summary>Read a bounded live page in one exact subscription/producer lane, optionally filtered by failure code.</summary>
    /// <remarks>Orders by dead-letter time then database UUID order. Cursors are positions, not authorization or snapshots.</remarks>
    /// <param name="transaction">The caller's open transaction.</param>
    /// <param name="subscriptionKey">The exact subscription.</param>
    /// <param name="producerKey">The exact producer namespace.</param>
    /// <param name="query">Page size, code filter and continuation.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>A detached page.</returns>
    /// <exception cref="ArgumentException">A key is one that
    /// <see cref="MessagingStorageRules.AdmitKey"/> refuses; nothing is read or written.</exception>
    Task<InboxDeadLetterPage> ListAsync(
        DbTransaction transaction,
        string subscriptionKey,
        string producerKey,
        InboxDeadLetterQuery query,
        CancellationToken cancellationToken = default
    );

    /// <summary>Read current dead-letter metadata, or null for missing, invisible or no longer dead-lettered work.</summary>
    /// <param name="transaction">The caller's open transaction.</param>
    /// <param name="subscriptionKey">The exact subscription.</param>
    /// <param name="producerKey">The exact producer namespace.</param>
    /// <param name="messageId">The retained identity.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>Detached metadata, or null.</returns>
    /// <exception cref="ArgumentException">A key is one that
    /// <see cref="MessagingStorageRules.AdmitKey"/> refuses; nothing is read or written.</exception>
    Task<InboxDeadLetter?> GetAsync(
        DbTransaction transaction,
        string subscriptionKey,
        string producerKey,
        Guid messageId,
        CancellationToken cancellationToken = default
    );

    /// <summary>Make one unprocessed dead letter eligible only in the observed receipt generation and revision.</summary>
    /// <remarks>Retains total failures and the complete envelope. The transition takes effect when the caller
    /// commits; do not infer rollback from a lost commit response.</remarks>
    /// <param name="transaction">The caller's open transaction.</param>
    /// <param name="subscriptionKey">The exact subscription.</param>
    /// <param name="producerKey">The exact producer namespace.</param>
    /// <param name="messageId">The retained identity.</param>
    /// <param name="expectedReceiptId">The receipt generation the operator observed.</param>
    /// <param name="expectedRevision">The revision the operator observed.</param>
    /// <param name="cancellationToken">Cancels the retry.</param>
    /// <returns>Whether the transition was written in the transaction.</returns>
    /// <exception cref="ArgumentException">A key is one that
    /// <see cref="MessagingStorageRules.AdmitKey"/> refuses; nothing is read or written.</exception>
    Task<InboxRetryResult> RetryAsync(
        DbTransaction transaction,
        string subscriptionKey,
        string producerKey,
        Guid messageId,
        Guid expectedReceiptId,
        long expectedRevision,
        CancellationToken cancellationToken = default
    );
}

/// <summary>Operator retry outcome in the caller's transaction.</summary>
public enum InboxRetryResult
{
    /// <summary>Dead-letter state cleared and eligibility written for the unchanged delivery.</summary>
    Retried = 1,

    /// <summary>Missing/invisible, completed, not dead-lettered or stale state; no transition applied.</summary>
    NotApplied = 2,
}
