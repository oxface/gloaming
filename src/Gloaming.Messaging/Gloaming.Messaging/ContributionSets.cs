using System.Data.Common;
using Gloaming.Json;

namespace Gloaming.Messaging;

/// <summary>Contribution sets in one pair of tables, on the caller's transaction. The admission and
/// decisions are the same on every database and live here; each database package derives a sealed
/// store whose protected steps issue that database's statements.</summary>
/// <remarks>
/// <para>
/// Notices go through the module's <see cref="IOutbox{TStore}"/> and the timeout signal through its
/// <see cref="IDueIntents{TStore}"/>, on the same transaction. The object opens no connection and
/// holds no transaction.
/// </para>
/// <para>
/// Gloaming's database packages derive this class; it is not a supported extension point, and its
/// protected steps may change in any release together with those packages.
/// </para>
/// </remarks>
/// <typeparam name="TStore">The key naming the module's registration.</typeparam>
public abstract class ContributionSets<TStore> : IContributionSets<TStore>
{
    private readonly IOutbox<TStore> _outbox;
    private readonly IDueIntents<TStore> _dueIntents;
    private readonly int _maximumPayloadBytes;
    private readonly int _maximumExpected;

    /// <summary>Called by a database package's store; see the class remarks.</summary>
    /// <param name="outbox">The module's outbox in the same database, for the notices.</param>
    /// <param name="dueIntents">The module's due intents in the same database, for the timeout
    /// signal.</param>
    /// <param name="maximumPayloadBytes">The most UTF-8 bytes of JSON text a contribution or a
    /// retained notice can have.</param>
    /// <param name="maximumExpected">The most contributors a registered set can expect.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maximumPayloadBytes"/> or
    /// <paramref name="maximumExpected"/> is not positive.</exception>
    protected ContributionSets(
        IOutbox<TStore> outbox,
        IDueIntents<TStore> dueIntents,
        int maximumPayloadBytes,
        int maximumExpected
    )
    {
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(dueIntents);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumPayloadBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumExpected);

        _outbox = outbox;
        _dueIntents = dueIntents;
        _maximumPayloadBytes = maximumPayloadBytes;
        _maximumExpected = maximumExpected;
    }

    /// <inheritdoc />
    public async Task RegisterAsync(
        DbTransaction transaction,
        ContributionSetKey key,
        ContributionSetDefinition definition,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(definition);
        if (definition.Expected.Count > _maximumExpected)
            throw new ArgumentException(
                $"The store accepts at most {_maximumExpected} expected contributors.",
                nameof(definition)
            );

        // Every notice is checked before the first write.
        AdmitNotice(definition.Completion);
        if (definition.Timeout is { } notices)
        {
            AdmitNotice(notices.Signal);
            AdmitNotice(notices.Outcome);
        }

        cancellationToken.ThrowIfCancellationRequested();

        // Due intents can have a smaller budget of their own, so they refuse before the set is
        // written.
        if (definition.Timeout is { } timeout)
            await _dueIntents.StageAsync(
                transaction,
                SignalKey(key),
                timeout.DueAt,
                timeout.Signal,
                cancellationToken
            );

        await InsertSetAsync(
            MessagingStorageRules.Connection(transaction),
            transaction,
            key,
            RetainedContributionSet.From(definition),
            cancellationToken
        );
    }

    /// <inheritdoc />
    public async Task<ContributionResult> AddAsync(
        DbTransaction transaction,
        ContributionSetKey key,
        string contributorId,
        ContributionValue value,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(key);
        MessagingStorageRules.AdmitKey(contributorId, nameof(contributorId));
        ArgumentNullException.ThrowIfNull(value);
        JsonAdmission.AdmitSize(value.Payload, "contribution payload", _maximumPayloadBytes);
        cancellationToken.ThrowIfCancellationRequested();

        var connection = MessagingStorageRules.Connection(transaction);
        var (retained, definition) = await LockAsync(
            connection,
            transaction,
            key,
            cancellationToken
        );
        if (!definition.Expected.Contains(contributorId, StringComparer.Ordinal))
            throw new ArgumentException(
                "The contribution set does not expect this contributor.",
                nameof(contributorId)
            );

        // A repeat is compared even after the set closed, so a retry gets the same answer.
        var previous = await ReadContributionAsync(
            connection,
            transaction,
            key,
            contributorId,
            cancellationToken
        );
        if (previous is not null)
            return previous.Rebuild().HasSameContent(value)
                ? ContributionResult.Duplicate
                : throw new ContributionConflictException();

        if (retained.State == ContributionSetState.Completed)
            return ContributionResult.AlreadyCompleted;

        if (retained.State == ContributionSetState.TimedOut)
            return ContributionResult.AlreadyTimedOut;

        int received = await CountContributionsAsync(
            connection,
            transaction,
            key,
            cancellationToken
        );
        // The outbox can refuse the notice's size, so it goes before every other write.
        bool complete = received + 1 >= definition.Required;
        if (complete)
        {
            await _outbox.EnqueueAsync(transaction, definition.Completion, cancellationToken);
            if (definition.Timeout is not null)
                await SuppressSignalAsync(transaction, key, cancellationToken);
        }

        await InsertContributionAsync(
            connection,
            transaction,
            key,
            contributorId,
            value,
            cancellationToken
        );
        if (!complete)
            return ContributionResult.Accepted;

        await UpdateSetAsync(
            connection,
            transaction,
            key,
            ContributionSetState.Completed,
            cancellationToken
        );
        return ContributionResult.Completed;
    }

    /// <inheritdoc />
    public async Task<ContributionTimeoutResult> TimeoutAsync(
        DbTransaction transaction,
        ContributionSetKey key,
        DateTimeOffset observedAt,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(key);
        MessagingStorageRules.AdmitInstant(observedAt, nameof(observedAt));
        cancellationToken.ThrowIfCancellationRequested();

        var connection = MessagingStorageRules.Connection(transaction);
        var (retained, definition) = await LockAsync(
            connection,
            transaction,
            key,
            cancellationToken
        );
        if (definition.Timeout is not { } timeout)
            throw new InvalidOperationException("The contribution set has no timeout.");

        if (retained.State == ContributionSetState.Completed)
            return ContributionTimeoutResult.AlreadyCompleted;

        if (retained.State == ContributionSetState.TimedOut)
            return ContributionTimeoutResult.AlreadyTimedOut;

        if (observedAt < timeout.DueAt)
            return ContributionTimeoutResult.NotDue;

        // The outbox can refuse the outcome's size, so it goes before every other write.
        await _outbox.EnqueueAsync(transaction, timeout.Outcome, cancellationToken);
        await SuppressSignalAsync(transaction, key, cancellationToken);
        await UpdateSetAsync(
            connection,
            transaction,
            key,
            ContributionSetState.TimedOut,
            cancellationToken
        );
        return ContributionTimeoutResult.TimedOut;
    }

    /// <summary>Refuses, before any statement, a transaction this database cannot lock a set with:
    /// an ambient <c>System.Transactions</c> transaction beside it, or an isolation the locking
    /// depends on.</summary>
    /// <param name="transaction">The caller's transaction.</param>
    /// <exception cref="InvalidOperationException">The transaction is refused.</exception>
    protected abstract void RequireLocking(DbTransaction transaction);

    /// <summary>Inserts one set, with a plain insert whose unique violation propagates. Refuses an
    /// ambient <c>System.Transactions</c> transaction first; any isolation is accepted.</summary>
    /// <param name="connection">The transaction's connection.</param>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="key">The set's identity.</param>
    /// <param name="retained">The values to store.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>A task that completes when the row is inserted.</returns>
    protected abstract Task InsertSetAsync(
        DbConnection connection,
        DbTransaction transaction,
        ContributionSetKey key,
        RetainedContributionSet retained,
        CancellationToken cancellationToken
    );

    /// <summary>Locks the set until the caller's transaction ends, waiting for another holder, and
    /// reads the values that holder committed.</summary>
    /// <param name="connection">The transaction's connection.</param>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="key">The set's identity.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>The locked set's stored values, or null when none is visible.</returns>
    protected abstract Task<RetainedContributionSet?> LockSetAsync(
        DbConnection connection,
        DbTransaction transaction,
        ContributionSetKey key,
        CancellationToken cancellationToken
    );

    /// <summary>Reads what one contributor added to the locked set.</summary>
    /// <param name="connection">The transaction's connection.</param>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="key">The set's identity.</param>
    /// <param name="contributorId">The contributor.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>The stored content, or null when the contributor added none.</returns>
    protected abstract Task<RetainedContribution?> ReadContributionAsync(
        DbConnection connection,
        DbTransaction transaction,
        ContributionSetKey key,
        string contributorId,
        CancellationToken cancellationToken
    );

    /// <summary>Counts the locked set's contributions.</summary>
    /// <param name="connection">The transaction's connection.</param>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="key">The set's identity.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>The number of contributions.</returns>
    protected abstract Task<int> CountContributionsAsync(
        DbConnection connection,
        DbTransaction transaction,
        ContributionSetKey key,
        CancellationToken cancellationToken
    );

    /// <summary>Inserts one contributor's content into the locked set.</summary>
    /// <param name="connection">The transaction's connection.</param>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="key">The set's identity.</param>
    /// <param name="contributorId">The contributor.</param>
    /// <param name="value">The content, already within the budget.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>A task that completes when the row is inserted.</returns>
    protected abstract Task InsertContributionAsync(
        DbConnection connection,
        DbTransaction transaction,
        ContributionSetKey key,
        string contributorId,
        ContributionValue value,
        CancellationToken cancellationToken
    );

    /// <summary>Writes the locked set's terminal state.</summary>
    /// <param name="connection">The transaction's connection.</param>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="key">The set's identity.</param>
    /// <param name="state">The new state.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>A task that completes when the row is updated.</returns>
    protected abstract Task UpdateSetAsync(
        DbConnection connection,
        DbTransaction transaction,
        ContributionSetKey key,
        ContributionSetState state,
        CancellationToken cancellationToken
    );

    private async Task<(
        RetainedContributionSet Retained,
        ContributionSetDefinition Definition
    )> LockAsync(
        DbConnection connection,
        DbTransaction transaction,
        ContributionSetKey key,
        CancellationToken cancellationToken
    )
    {
        RequireLocking(transaction);
        var retained = await LockSetAsync(connection, transaction, key, cancellationToken)
            ?? throw new InvalidOperationException("The contribution set does not exist.");
        return (retained, retained.Rebuild());
    }

    private async Task SuppressSignalAsync(
        DbTransaction transaction,
        ContributionSetKey key,
        CancellationToken cancellationToken
    )
    {
        // A released signal cannot be recalled; its receiver finds the set closed. A missing one is
        // found after the notice was enqueued, so the caller has to roll back.
        if (
            await _dueIntents.SuppressAsync(transaction, SignalKey(key), cancellationToken)
            == DueIntentSuppression.Missing
        )
            throw new InvalidDataException(
                "The contribution set's timeout signal is not retained as a due intent."
            );
    }

    private void AdmitNotice(OutgoingMessage notice) =>
        JsonAdmission.AdmitSize(notice.Payload, "message payload", _maximumPayloadBytes);

    private static DueIntentKey SignalKey(ContributionSetKey key) =>
        new(key.ScopeKey, key.WorkId, key.GenerationId);
}
