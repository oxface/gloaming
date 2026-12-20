using System.Data.Common;

namespace Gloaming.Messaging;

/// <summary>Bounded metadata inspection and identity-preserving retry of retained outgoing dead letters.</summary>
/// <remarks>Authorize every invocation in consumer code. Each operation runs on the caller's open
/// transaction, which the caller commits.</remarks>
/// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
public interface IOutboxDeadLetters<TStore>
{
    /// <summary>Read a bounded live page in one exact route, optionally filtered by failure code.</summary>
    /// <remarks>Database time/UUID ordering; cursors are positions, not authority or snapshots.</remarks>
    /// <param name="transaction">The caller's open transaction.</param>
    /// <param name="routeKey">The exact route.</param>
    /// <param name="query">Page size, code filter and continuation.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>A detached page.</returns>
    /// <exception cref="ArgumentException">A key is one that
    /// <see cref="MessagingStorageRules.AdmitKey"/> refuses; nothing is read or written.</exception>
    Task<OutboxDeadLetterPage> ListAsync(
        DbTransaction transaction,
        string routeKey,
        OutboxDeadLetterQuery query,
        CancellationToken cancellationToken = default
    );

    /// <summary>Read current dead-letter metadata, or null for missing, invisible or inapplicable work.</summary>
    /// <param name="transaction">The caller's open transaction.</param>
    /// <param name="routeKey">The exact route.</param>
    /// <param name="messageId">The retained identity.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>Detached metadata, or null.</returns>
    /// <exception cref="ArgumentException">A key is one that
    /// <see cref="MessagingStorageRules.AdmitKey"/> refuses; nothing is read or written.</exception>
    Task<OutboxDeadLetter?> GetAsync(
        DbTransaction transaction,
        string routeKey,
        Guid messageId,
        CancellationToken cancellationToken = default
    );

    /// <summary>Make one undispatched dead letter eligible only at the observed revision.</summary>
    /// <remarks>Retains the complete envelope and total counts. The transition takes effect when the
    /// caller commits; a missing commit response does not prove rollback.</remarks>
    /// <param name="transaction">The caller's open transaction.</param>
    /// <param name="routeKey">The exact route.</param>
    /// <param name="messageId">The retained identity.</param>
    /// <param name="expectedRevision">The revision the operator observed.</param>
    /// <param name="cancellationToken">Cancels the retry.</param>
    /// <returns>Whether the transition was written in the transaction.</returns>
    /// <exception cref="ArgumentException">A key is one that
    /// <see cref="MessagingStorageRules.AdmitKey"/> refuses; nothing is read or written.</exception>
    Task<OutboxRetryResult> RetryAsync(
        DbTransaction transaction,
        string routeKey,
        Guid messageId,
        long expectedRevision,
        CancellationToken cancellationToken = default
    );
}

/// <summary>Observed operator retry outcome in the caller's transaction.</summary>
public enum OutboxRetryResult
{
    /// <summary>Eligibility was written for the unchanged retained message.</summary>
    Retried = 1,

    /// <summary>Missing/invisible, wrong route, completed, active/pending or stale state; no transition applied.</summary>
    NotApplied = 2,
}
