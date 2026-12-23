using System.Data.Common;

namespace Gloaming.Messaging;

/// <summary>Sets of named contributions of one owning module. A set enqueues one completion notice
/// when enough expected contributors have added theirs, or one timeout outcome instead.</summary>
/// <remarks>
/// Every operation writes at once on the caller's open transaction and never commits, so its result
/// is provisional until the caller commits. Commit only when every write in the transaction
/// succeeded; when an operation throws, roll the transaction back. The required count is technical
/// readiness only: participants, authorization, approval and which generation is current stay with
/// the consumer. An EF caller begins the transaction through its context and passes
/// <c>GetDbTransaction()</c>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's registration, such as its EF context type.
/// It is never resolved to a store.</typeparam>
public interface IContributionSets<TStore>
{
    /// <summary>Inserts one open set and, when the definition has a timeout, stages its signal as a
    /// due intent under the key (scope, work, generation).</summary>
    /// <remarks>A retained key cannot be reused: the insert then fails with the driver's
    /// unique-violation exception. Registering another generation doesn't close an earlier
    /// one.</remarks>
    /// <param name="transaction">The caller's open transaction.</param>
    /// <param name="key">The set's complete identity.</param>
    /// <param name="definition">The expected contributors, required count and notices.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A task that completes when the rows are inserted in the transaction.</returns>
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

    /// <summary>Locks the set, waiting for another operation on it, and retains one contributor's
    /// content or compares it with what that contributor already added. The contribution that
    /// reaches the required count enqueues the completion notice and suppresses a pending timeout
    /// signal.</summary>
    /// <remarks>Reads no clock: a contribution can still complete the set after the timeout's due
    /// instant if no timeout closed it.</remarks>
    /// <param name="transaction">The caller's open transaction, at the isolation the storage package
    /// requires.</param>
    /// <param name="key">The set's complete identity.</param>
    /// <param name="contributorId">One of the set's expected contributors.</param>
    /// <param name="value">The contributor's content.</param>
    /// <param name="cancellationToken">Cancels the operation, including the wait where the driver
    /// supports it.</param>
    /// <returns>Whether the content was retained, repeated or too late.</returns>
    /// <exception cref="ArgumentException"><paramref name="contributorId"/> is one that
    /// <see cref="MessagingStorageRules.AdmitKey"/> refuses or the set doesn't expect.</exception>
    /// <exception cref="ContributionConflictException">The contributor already added different
    /// content.</exception>
    /// <exception cref="InvalidOperationException">No visible set has the key, or row security lets
    /// the role select the set but not update it.</exception>
    /// <exception cref="InvalidDataException">The retained set or this contributor's retained
    /// content is unreadable; nothing is written. Also thrown when this contribution completes the
    /// set and its timeout signal is no longer retained: the transaction then holds the completion
    /// notice and must be rolled back.</exception>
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

    /// <summary>Locks the set, waiting for another operation on it, and closes it with its timeout
    /// outcome if it is open and due at <paramref name="observedAt"/>.</summary>
    /// <remarks>The receiver of the released signal calls this after checking its own relevance; the
    /// signal alone closes nothing.</remarks>
    /// <param name="transaction">The caller's open transaction, at the isolation the storage package
    /// requires.</param>
    /// <param name="key">The set's complete identity.</param>
    /// <param name="observedAt">The caller's current instant, in UTC at whole microseconds.</param>
    /// <param name="cancellationToken">Cancels the operation, including the wait where the driver
    /// supports it.</param>
    /// <returns>Whether the set timed out, is not due or was already closed.</returns>
    /// <exception cref="ArgumentException"><paramref name="observedAt"/> has an offset or a fraction
    /// of a microsecond.</exception>
    /// <exception cref="InvalidOperationException">No visible set has the key, row security lets the
    /// role select the set but not update it, or the set has no timeout.</exception>
    /// <exception cref="InvalidDataException">The retained set is unreadable; nothing is written.
    /// Contributions are not read. Also thrown when the set times out and its timeout signal is no
    /// longer retained: the transaction then holds the outcome and must be rolled back.</exception>
    /// <exception cref="System.Text.Json.JsonException">The outbox refuses the outcome as longer
    /// than its budget; nothing is written.</exception>
    Task<ContributionTimeoutResult> TimeoutAsync(
        DbTransaction transaction,
        ContributionSetKey key,
        DateTimeOffset observedAt,
        CancellationToken cancellationToken = default
    );
}
