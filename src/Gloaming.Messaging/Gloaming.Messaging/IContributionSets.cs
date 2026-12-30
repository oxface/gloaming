using System.Data.Common;

namespace Gloaming.Messaging;

/// <summary>Collects named contributions into the sets of one owning module and enqueues one notice
/// per set.</summary>
/// <remarks>
/// A set enqueues its completion notice when enough expected contributors have added theirs, or its
/// timeout outcome instead. Every operation writes at once on the caller's open transaction and
/// never commits, so its result is provisional until the caller commits. Commit only when every
/// write in the transaction succeeded; when an operation throws, roll the transaction back. The
/// required count is technical readiness only: participants, authorization, approval and which
/// generation is current stay with the consumer. An EF caller begins the transaction through its
/// context and passes <c>GetDbTransaction()</c>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's registration, such as its EF context type.
/// It is never resolved to a store.</typeparam>
public interface IContributionSets<TStore>
{
    /// <summary>Inserts one open set and, when the definition has a timeout, stages its signal as a
    /// due intent under the key (scope, work, generation).</summary>
    /// <remarks>The key of a stored set cannot be reused: the insert then fails with the driver's
    /// unique-violation exception. Registering another generation doesn't close an earlier
    /// one.</remarks>
    /// <param name="transaction">The caller's open transaction.</param>
    /// <param name="key">The set's complete identity.</param>
    /// <param name="definition">The expected contributors, required count and notices.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A task that completes when the rows are inserted in the transaction.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed. What the driver threw because of it is the inner exception, and so is what the
    /// module's outbox or due intents ended with after the cancellation, when that was a
    /// cancellation of another token or had a <see cref="DbException"/> in its chain. Roll the
    /// transaction back: the timeout's signal can already be staged in it, without the set. SQLite
    /// doesn't interrupt a wait for a lock: there the call ends only when the lock is released or
    /// the command timeout passes.</exception>
    /// <exception cref="InvalidOperationException">An ambient transaction is current or the
    /// transaction has ended.</exception>
    /// <exception cref="ArgumentException">The definition expects more contributors than the store
    /// accepts; nothing is written.</exception>
    /// <exception cref="System.Text.Json.JsonException">A notice's payload is longer than the
    /// store's budget; nothing is written.</exception>
    Task RegisterAsync(
        DbTransaction transaction,
        ContributionSetKey key,
        ContributionSetDefinition definition,
        CancellationToken cancellationToken = default
    );

    /// <summary>Stores one contributor's content in the set, or compares it with what that
    /// contributor already added.</summary>
    /// <remarks>Locks the set, waiting for another operation on it. The contribution that reaches
    /// the required count enqueues the completion notice and suppresses a pending timeout signal.
    /// A contribution can still complete the set after the timeout's due instant if no timeout
    /// has closed it. The database clock records when the set closes.</remarks>
    /// <param name="transaction">The caller's open transaction, at the isolation the storage package
    /// requires.</param>
    /// <param name="key">The set's complete identity.</param>
    /// <param name="contributorId">One of the set's expected contributors.</param>
    /// <param name="value">The contributor's content.</param>
    /// <param name="cancellationToken">Cancels the operation, including the wait where the driver
    /// supports it.</param>
    /// <returns>Whether the content was stored, completed the set, repeated or came too
    /// late.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed. What the driver threw because of it is the inner exception, and so is what the
    /// module's outbox or due intents ended with after the cancellation, when that was a
    /// cancellation of another token or had a <see cref="DbException"/> in its chain. Roll the
    /// transaction back: a notice can already be enqueued in it, without the contribution. SQLite
    /// doesn't interrupt a wait for a lock: there the call ends only when the lock is released or
    /// the command timeout passes.</exception>
    /// <exception cref="ArgumentException"><paramref name="contributorId"/> is one that
    /// <see cref="MessagingStorageRules.AdmitKey"/> refuses or the set doesn't expect.</exception>
    /// <exception cref="ContributionConflictException">The contributor already added different
    /// content.</exception>
    /// <exception cref="InvalidOperationException">No visible set has the key, or row security lets
    /// the role select the set but not update it. Also when an ambient transaction is current, the
    /// transaction has ended, or its isolation is not the one the storage package
    /// requires.</exception>
    /// <exception cref="InvalidDataException">The stored set or this contributor's stored content
    /// is unreadable; nothing is written.</exception>
    /// <exception cref="System.Text.Json.JsonException">The content's JSON text is longer than the
    /// store's budget, or the outbox refuses the completion notice as longer than its own; nothing
    /// is written.</exception>
    Task<ContributionResult> AddAsync(
        DbTransaction transaction,
        ContributionSetKey key,
        string contributorId,
        ContributionValue value,
        CancellationToken cancellationToken = default
    );

    /// <summary>Closes the set with its timeout outcome if it is open and due at
    /// <paramref name="observedAt"/>.</summary>
    /// <remarks>Locks the set, waiting for another operation on it. The receiver of the released
    /// signal calls this after checking that the set still matters to it; the signal alone closes
    /// nothing.</remarks>
    /// <param name="transaction">The caller's open transaction, at the isolation the storage package
    /// requires.</param>
    /// <param name="key">The set's complete identity.</param>
    /// <param name="observedAt">The caller's current instant, in UTC at whole microseconds.</param>
    /// <param name="cancellationToken">Cancels the operation, including the wait where the driver
    /// supports it.</param>
    /// <returns>Whether the set timed out, is not due or was already closed.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed. What the driver threw because of it is the inner exception, and so is what the
    /// module's outbox or due intents ended with after the cancellation, when that was a
    /// cancellation of another token or had a <see cref="DbException"/> in its chain. Roll the
    /// transaction back: a notice can already be enqueued in it, while the set is still open.
    /// SQLite doesn't interrupt a wait for a lock: there the call ends only when the lock is
    /// released or the command timeout passes.</exception>
    /// <exception cref="ArgumentException"><paramref name="observedAt"/> has an offset or a fraction
    /// of a microsecond.</exception>
    /// <exception cref="InvalidOperationException">No visible set has the key, row security lets
    /// the role select the set but not update it, or the set has no timeout. Also when an ambient
    /// transaction is current, the transaction has ended, or its isolation is not the one the
    /// storage package requires.</exception>
    /// <exception cref="InvalidDataException">The stored set is unreadable; nothing is written.
    /// Contributions are not read.</exception>
    /// <exception cref="System.Text.Json.JsonException">The outbox refuses the outcome as longer
    /// than its budget; nothing is written.</exception>
    Task<ContributionTimeoutResult> TimeoutAsync(
        DbTransaction transaction,
        ContributionSetKey key,
        DateTimeOffset observedAt,
        CancellationToken cancellationToken = default
    );
}
