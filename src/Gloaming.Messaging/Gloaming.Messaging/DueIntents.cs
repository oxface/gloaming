using System.Data.Common;
using Gloaming.Json;

namespace Gloaming.Messaging;

/// <summary>Finite future messages in one occurrence table, on the caller's transaction. The
/// admission and decisions are the same on every database and live here; each database package
/// derives a sealed store whose protected steps issue that database's statements.</summary>
/// <remarks>
/// <para>
/// Release is one step, not a loop over rows: the database selects, copies and marks a batch, so no
/// envelope leaves it. The object opens no connection and holds no transaction.
/// </para>
/// <para>
/// Gloaming's database packages derive this class; it is not a supported extension point, and its
/// protected steps may change in any release together with those packages.
/// </para>
/// </remarks>
/// <typeparam name="TStore">The key naming the module's registration.</typeparam>
public abstract class DueIntents<TStore> : IDueIntents<TStore>
{
    private readonly int _maximumPayloadBytes;

    /// <summary>Called by a database package's store; see the class remarks.</summary>
    /// <param name="maximumPayloadBytes">The most UTF-8 bytes of JSON text a staged payload can
    /// have.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maximumPayloadBytes"/> is not
    /// positive.</exception>
    protected DueIntents(int maximumPayloadBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumPayloadBytes);

        _maximumPayloadBytes = maximumPayloadBytes;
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
        JsonAdmission.AdmitSize(message.Payload, "message payload", _maximumPayloadBytes);
        cancellationToken.ThrowIfCancellationRequested();

        await InsertAsync(
            MessagingStorageRules.Connection(transaction),
            transaction,
            key,
            dueAt,
            message,
            cancellationToken
        );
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
        cancellationToken.ThrowIfCancellationRequested();
        RequireLocking(transaction);

        var connection = MessagingStorageRules.Connection(transaction);
        switch (await LockAsync(connection, transaction, key, cancellationToken))
        {
            case null:
                return DueIntentSuppression.Missing;
            case DueIntentState.Cancelled:
                return DueIntentSuppression.AlreadyCancelled;
            case DueIntentState.Released:
                return DueIntentSuppression.AlreadyReleased;
            case DueIntentState.Pending:
                await CancelAsync(connection, transaction, key, cancellationToken);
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
        int maximum,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        MessagingStorageRules.AdmitKey(scopeKey, nameof(scopeKey));
        ArgumentOutOfRangeException.ThrowIfEqual(scheduleId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximum, 1);
        cancellationToken.ThrowIfCancellationRequested();
        RequireLocking(transaction);

        var connection = MessagingStorageRules.Connection(transaction);
        int suppressed = await CancelPendingAsync(
            connection,
            transaction,
            scopeKey,
            scheduleId,
            maximum,
            cancellationToken
        );
        // A batch can come up short because a release it waited for took a row, so its size says
        // nothing about what is left.
        return new(
            suppressed,
            await HasPendingAsync(connection, transaction, scopeKey, scheduleId, cancellationToken)
        );
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Guid>> ReleaseAsync(
        DbTransaction transaction,
        string scopeKey,
        DateTimeOffset cutoff,
        int maximum,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        MessagingStorageRules.AdmitKey(scopeKey, nameof(scopeKey));
        MessagingStorageRules.AdmitInstant(cutoff, nameof(cutoff));
        ArgumentOutOfRangeException.ThrowIfLessThan(maximum, 1);
        cancellationToken.ThrowIfCancellationRequested();
        RequireLocking(transaction);

        return await ReleaseBatchAsync(
            MessagingStorageRules.Connection(transaction),
            transaction,
            scopeKey,
            cutoff,
            maximum,
            cancellationToken
        );
    }

    /// <summary>Refuses, before any statement, a transaction this database cannot suppress or
    /// release with: an ambient <c>System.Transactions</c> transaction beside it, or an isolation
    /// the locking depends on.</summary>
    /// <param name="transaction">The caller's transaction.</param>
    /// <exception cref="InvalidOperationException">The transaction is refused.</exception>
    protected abstract void RequireLocking(DbTransaction transaction);

    /// <summary>Inserts one pending occurrence, with a plain insert whose unique violation
    /// propagates. Refuses an ambient <c>System.Transactions</c> transaction first; any isolation
    /// is accepted.</summary>
    /// <param name="connection">The transaction's connection.</param>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="key">The occurrence's identity.</param>
    /// <param name="dueAt">The due instant, already admitted; it must round-trip exactly.</param>
    /// <param name="message">The envelope, already within the budget.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>A task that completes when the row is inserted.</returns>
    protected abstract Task InsertAsync(
        DbConnection connection,
        DbTransaction transaction,
        DueIntentKey key,
        DateTimeOffset dueAt,
        OutgoingMessage message,
        CancellationToken cancellationToken
    );

    /// <summary>Locks the occurrence until the caller's transaction ends, waiting for another
    /// holder, and reads the state that holder committed.</summary>
    /// <param name="connection">The transaction's connection.</param>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="key">The occurrence's identity.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>The locked occurrence's state, or null when none is visible.</returns>
    protected abstract Task<DueIntentState?> LockAsync(
        DbConnection connection,
        DbTransaction transaction,
        DueIntentKey key,
        CancellationToken cancellationToken
    );

    /// <summary>Marks the pending occurrence cancelled, with the database's current time as its closing
    /// time, under the lock <see cref="LockAsync"/> took.</summary>
    /// <param name="connection">The transaction's connection.</param>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="key">The occurrence's identity.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>A task that completes when the row is updated.</returns>
    protected abstract Task CancelAsync(
        DbConnection connection,
        DbTransaction transaction,
        DueIntentKey key,
        CancellationToken cancellationToken
    );

    /// <summary>Marks up to <paramref name="maximum"/> pending occurrences of one schedule
    /// cancelled, with the database's current time as their closing time, in order of due instant and
    /// occurrence, waiting for rows another transaction holds.</summary>
    /// <param name="connection">The transaction's connection.</param>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="scopeKey">The scope.</param>
    /// <param name="scheduleId">The schedule.</param>
    /// <param name="maximum">The most rows to change.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>The number of rows changed.</returns>
    protected abstract Task<int> CancelPendingAsync(
        DbConnection connection,
        DbTransaction transaction,
        string scopeKey,
        Guid scheduleId,
        int maximum,
        CancellationToken cancellationToken
    );

    /// <summary>Whether the schedule has a pending occurrence, in a statement that sees what
    /// <see cref="CancelPendingAsync"/> waited for.</summary>
    /// <param name="connection">The transaction's connection.</param>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="scopeKey">The scope.</param>
    /// <param name="scheduleId">The schedule.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>True when a visible occurrence is pending.</returns>
    protected abstract Task<bool> HasPendingAsync(
        DbConnection connection,
        DbTransaction transaction,
        string scopeKey,
        Guid scheduleId,
        CancellationToken cancellationToken
    );

    /// <summary>Selects up to <paramref name="maximum"/> pending occurrences of the scope due at or
    /// before <paramref name="cutoff"/>, in order of due instant, schedule and occurrence; copies
    /// their envelope columns into the outbox table and marks exactly those released, with the
    /// database's current time as their closing time. Where the
    /// database locks rows, it locks only the selected ones and skips those another transaction
    /// holds; a single-writer database takes its write lock first. The envelope never leaves the
    /// database, and a unique violation propagates.</summary>
    /// <param name="connection">The transaction's connection.</param>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="scopeKey">The scope.</param>
    /// <param name="cutoff">The latest eligible due instant.</param>
    /// <param name="maximum">The most rows to release.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>The copied delivery identities, in selection order.</returns>
    protected abstract Task<IReadOnlyList<Guid>> ReleaseBatchAsync(
        DbConnection connection,
        DbTransaction transaction,
        string scopeKey,
        DateTimeOffset cutoff,
        int maximum,
        CancellationToken cancellationToken
    );
}
