using System.Data.Common;
using Gloaming.Json;

namespace Gloaming.Messaging.StorageAuthoring;

/// <summary>Keeps messages that are due later in one table, on the caller's transaction.</summary>
/// <remarks>
/// <para>
/// Release is one step, not a loop over rows: the database selects, copies and marks a batch, so no
/// envelope leaves it. The object opens no connection and holds no transaction.
/// </para>
/// <para>
/// The checks and decisions are the same on every database and live here. Gloaming's database
/// packages derive this class with the statements of their database; it is not a supported
/// extension point, and its protected steps may change in any release together with those packages.
/// </para>
/// </remarks>
/// <typeparam name="TStore">The key naming the module's registration.</typeparam>
public abstract class DueIntents<TStore> : IDueIntents<TStore>
{
    private readonly int _maxPayloadBytes;

    /// <summary>Called by a database package's store; see the class remarks.</summary>
    /// <param name="maxPayloadBytes">The most UTF-8 bytes of JSON text a staged payload can
    /// have.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxPayloadBytes"/> is not
    /// positive.</exception>
    protected DueIntents(int maxPayloadBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPayloadBytes);

        _maxPayloadBytes = maxPayloadBytes;
    }

    /// <inheritdoc />
    public async Task StageAsync(
        DbTransaction transaction,
        DueIntentKey key,
        DateTimeOffset dueAt,
        OutgoingMessage message,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(key);
        MessagingStorageRules.AdmitInstant(dueAt, nameof(dueAt));
        ArgumentNullException.ThrowIfNull(message);
        JsonAdmission.AdmitSize(message.Payload, "message payload", _maxPayloadBytes);

        await InsertAsync(transaction, key, dueAt, message, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<DueIntentSuppression> SuppressAsync(
        DbTransaction transaction,
        DueIntentKey key,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(key);
        RequireLocking(transaction);

        switch (await LockAsync(transaction, key, cancellationToken))
        {
            case null:
                return DueIntentSuppression.Missing;
            case DueIntentState.Suppressed:
                return DueIntentSuppression.AlreadySuppressed;
            case DueIntentState.Released:
                return DueIntentSuppression.AlreadyReleased;
            case DueIntentState.Pending:
                await MarkSuppressedAsync(transaction, key, cancellationToken);
                return DueIntentSuppression.Suppressed;
            default:
                throw new InvalidDataException("The retained occurrence state is invalid.");
        }
    }

    /// <inheritdoc />
    public async Task<DueIntentBatchSuppression> SuppressPendingAsync(
        DbTransaction transaction,
        string scopeKey,
        Guid scheduleId,
        int maxCount,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        MessagingStorageRules.AdmitKey(scopeKey, nameof(scopeKey));
        ArgumentOutOfRangeException.ThrowIfEqual(scheduleId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        RequireLocking(transaction);

        int suppressed = await SuppressBatchAsync(
            transaction,
            scopeKey,
            scheduleId,
            maxCount,
            cancellationToken
        );
        // A batch can come up short because a release it waited for took a row, so its size says
        // nothing about what is left.
        return new(
            suppressed,
            await HasPendingAsync(transaction, scopeKey, scheduleId, cancellationToken)
        );
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Guid>> ReleaseAsync(
        DbTransaction transaction,
        string scopeKey,
        DateTimeOffset cutoff,
        int maxCount,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        MessagingStorageRules.AdmitKey(scopeKey, nameof(scopeKey));
        MessagingStorageRules.AdmitInstant(cutoff, nameof(cutoff));
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        RequireLocking(transaction);

        return await ReleaseBatchAsync(transaction, scopeKey, cutoff, maxCount, cancellationToken);
    }

    /// <summary>Refuses, before any statement, a transaction this database cannot suppress or
    /// release with.</summary>
    /// <remarks>Refused are an ambient <c>System.Transactions</c> transaction beside it and an
    /// isolation the locking depends on.</remarks>
    /// <param name="transaction">The caller's transaction.</param>
    /// <exception cref="InvalidOperationException">The transaction is refused.</exception>
    protected abstract void RequireLocking(DbTransaction transaction);

    /// <summary>Inserts one pending occurrence, with a plain insert whose unique violation
    /// propagates.</summary>
    /// <remarks>Refuses an ambient <c>System.Transactions</c> transaction first; any isolation is
    /// accepted.</remarks>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="key">The occurrence's identity.</param>
    /// <param name="dueAt">The due instant, already checked; it must round-trip exactly.</param>
    /// <param name="message">The envelope, already within the budget.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>A task that completes when the row is inserted.</returns>
    protected abstract Task InsertAsync(
        DbTransaction transaction,
        DueIntentKey key,
        DateTimeOffset dueAt,
        OutgoingMessage message,
        CancellationToken cancellationToken
    );

    /// <summary>Locks the occurrence until the caller's transaction ends, waiting for another
    /// holder, and reads the state that holder committed.</summary>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="key">The occurrence's identity.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>The locked occurrence's state, or null when none is visible.</returns>
    protected abstract Task<DueIntentState?> LockAsync(
        DbTransaction transaction,
        DueIntentKey key,
        CancellationToken cancellationToken
    );

    /// <summary>Marks the pending occurrence suppressed, with the database's current time as its
    /// closing time, under the lock <see cref="LockAsync"/> took.</summary>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="key">The occurrence's identity.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>A task that completes when the row is updated.</returns>
    protected abstract Task MarkSuppressedAsync(
        DbTransaction transaction,
        DueIntentKey key,
        CancellationToken cancellationToken
    );

    /// <summary>Marks up to <paramref name="maxCount"/> pending occurrences of one schedule
    /// suppressed, in order of due instant and occurrence.</summary>
    /// <remarks>Their closing time is the database's current time. Waits for rows another
    /// transaction holds.</remarks>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="scopeKey">The scope.</param>
    /// <param name="scheduleId">The schedule.</param>
    /// <param name="maxCount">The most rows to change.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>The number of rows changed.</returns>
    protected abstract Task<int> SuppressBatchAsync(
        DbTransaction transaction,
        string scopeKey,
        Guid scheduleId,
        int maxCount,
        CancellationToken cancellationToken
    );

    /// <summary>Whether the schedule has a pending occurrence, in a statement that sees what
    /// <see cref="SuppressBatchAsync"/> waited for.</summary>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="scopeKey">The scope.</param>
    /// <param name="scheduleId">The schedule.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>True when a visible occurrence is pending.</returns>
    protected abstract Task<bool> HasPendingAsync(
        DbTransaction transaction,
        string scopeKey,
        Guid scheduleId,
        CancellationToken cancellationToken
    );

    /// <summary>Copies the envelope columns of up to <paramref name="maxCount"/> due occurrences of
    /// one scope into the outbox table and marks exactly those released.</summary>
    /// <remarks>
    /// Due are the pending occurrences at or before <paramref name="cutoff"/>, taken in order of
    /// due instant, schedule and occurrence. Their closing time is the database's current time.
    /// Where the database locks rows, only the taken ones are locked and those another transaction
    /// holds are skipped; a single-writer database takes its write lock first. The envelope never
    /// leaves the database, and a unique violation propagates.
    /// </remarks>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="scopeKey">The scope.</param>
    /// <param name="cutoff">The latest eligible due instant.</param>
    /// <param name="maxCount">The most rows to release.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>The copied message IDs, in release order.</returns>
    protected abstract Task<IReadOnlyList<Guid>> ReleaseBatchAsync(
        DbTransaction transaction,
        string scopeKey,
        DateTimeOffset cutoff,
        int maxCount,
        CancellationToken cancellationToken
    );
}
