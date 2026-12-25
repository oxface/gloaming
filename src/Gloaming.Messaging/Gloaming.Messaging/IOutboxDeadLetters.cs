using System.Data.Common;

namespace Gloaming.Messaging;

/// <summary>Bounded metadata inspection and identity-preserving redrive of retained outgoing dead letters.</summary>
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
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed.</exception>
    /// <exception cref="ArgumentException">A key is one that
    /// <see cref="MessagingStorageRules.AdmitKey"/> refuses; nothing is read or written.</exception>
    /// <exception cref="InvalidDataException">The stored ID of a message on the page can't be read,
    /// which can happen only where the database stores it as text.</exception>
    Task<DeadLetterPage<OutboxDeadLetter>> ListAsync(
        DbTransaction transaction,
        string routeKey,
        DeadLetterQuery query,
        CancellationToken cancellationToken = default
    );

    /// <summary>Read current dead-letter metadata, or null for missing, invisible or inapplicable work.</summary>
    /// <param name="transaction">The caller's open transaction.</param>
    /// <param name="routeKey">The exact route.</param>
    /// <param name="messageId">The retained identity.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>Detached metadata, or null.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed.</exception>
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
    /// <param name="cancellationToken">Cancels the redrive.</param>
    /// <returns>Whether the transition was written in the transaction.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed. SQLite can't interrupt a wait for its write lock, which ends with the driver's
    /// exception instead.</exception>
    /// <exception cref="ArgumentException">A key is one that
    /// <see cref="MessagingStorageRules.AdmitKey"/> refuses; nothing is read or written.</exception>
    Task<DeadLetterRedriveResult> RedriveAsync(
        DbTransaction transaction,
        string routeKey,
        Guid messageId,
        long expectedRevision,
        CancellationToken cancellationToken = default
    );
}
