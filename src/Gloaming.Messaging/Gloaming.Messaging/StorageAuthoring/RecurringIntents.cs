using System.Data.Common;
using System.Text.Json;

namespace Gloaming.Messaging.StorageAuthoring;

/// <summary>Recurring generations in one table, whose occurrences are staged as the module's due
/// intents, on the caller's transaction. Registering, planning and stopping are the same on every
/// database and live here; each database package derives a sealed store whose protected steps issue
/// that database's statements.</summary>
/// <remarks>
/// <para>
/// Every operation writes the generation and its occurrences at once and never commits, so its
/// result is provisional until the caller commits. When an operation throws, roll the transaction
/// back. The object opens no connection and holds no transaction.
/// </para>
/// <para>
/// Gloaming's database packages derive this class; it is not a supported extension point, and its
/// protected steps may change in any release together with those packages.
/// </para>
/// </remarks>
/// <typeparam name="TStore">The key naming the module's registration; also the due intents'
/// store key.</typeparam>
public abstract class RecurringIntents<TStore>
{
    private readonly IDueIntents<TStore> _dueIntents;

    /// <summary>Called by a database package's store; see the class remarks.</summary>
    /// <param name="dueIntents">The module's due intents, which occurrences are staged into and
    /// suppressed in.</param>
    protected RecurringIntents(IDueIntents<TStore> dueIntents)
    {
        ArgumentNullException.ThrowIfNull(dueIntents);

        _dueIntents = dueIntents;
    }

    /// <summary>Inserts a new active generation without planning it.</summary>
    /// <remarks>A retained key cannot be reused: the insert then fails with the driver's
    /// unique-violation exception. Registering another generation does not stop an earlier one;
    /// the consumer stops it and selects the current one in its own business row.</remarks>
    /// <param name="transaction">The caller's open transaction.</param>
    /// <param name="key">The generation's complete identity.</param>
    /// <param name="calendar">When occurrences are due. Its descriptor is retained.</param>
    /// <param name="missed">What planning does with occurrences that already passed. It is retained
    /// with the calendar.</param>
    /// <param name="cancellationToken">Cancels the insert.</param>
    /// <returns>A task that completes when the row is inserted in the transaction.</returns>
    /// <exception cref="InvalidOperationException">The calendar answered with an instant not after
    /// the one given, with an offset other than zero or with a fraction of a microsecond; nothing is
    /// inserted.</exception>
    public async Task RegisterAsync(
        DbTransaction transaction,
        RecurringIntentKey key,
        IRecurrenceCalendar calendar,
        MissedOccurrences missed,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(calendar);
        ArgumentNullException.ThrowIfNull(missed);

        await InsertAsync(
            MessagingStorageRules.Connection(transaction),
            transaction,
            key,
            new(
                Define(calendar, missed),
                RecurrencePlanner.Start(calendar).Write(),
                RecurringIntentState.Active
            ),
            cancellationToken
        );
    }

    /// <summary>Locks one generation, stages its next occurrences as due intents and writes its
    /// progress.</summary>
    /// <remarks>An observation earlier than the retained one plans at the retained one.</remarks>
    /// <param name="transaction">The caller's open transaction, at the isolation the storage package
    /// requires.</param>
    /// <param name="key">The generation's complete identity.</param>
    /// <param name="calendar">The calendar the generation was registered with.</param>
    /// <param name="missed">The policy the generation was registered with.</param>
    /// <param name="observedAt">The caller's current instant, in UTC at whole microseconds.</param>
    /// <param name="maximumExamined">The most elapsed occurrences to step through, at least
    /// 1.</param>
    /// <param name="envelope">A pure factory that returns an envelope with the supplied delivery
    /// ID.</param>
    /// <param name="cancellationToken">Cancels the operation, including the wait for another holder
    /// where the driver supports it.</param>
    /// <returns>What was staged and whether another call has work left.</returns>
    /// <exception cref="ArgumentException"><paramref name="observedAt"/> has an offset or a fraction
    /// of a microsecond.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maximumExamined"/> is less than
    /// 1.</exception>
    /// <exception cref="InvalidOperationException">No visible generation has the key, its retained
    /// calendar or policy differs, the calendar answered with an instant not after the one given,
    /// with an offset other than zero or with a fraction of a microsecond, or the factory changed the
    /// delivery ID.</exception>
    /// <exception cref="InvalidDataException">The retained progress is unreadable; nothing is
    /// written.</exception>
    public async Task<RecurrencePlan> PlanAsync(
        DbTransaction transaction,
        RecurringIntentKey key,
        IRecurrenceCalendar calendar,
        MissedOccurrences missed,
        DateTimeOffset observedAt,
        int maximumExamined,
        Func<RecurringOccurrence, OutgoingMessage> envelope,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(calendar);
        ArgumentNullException.ThrowIfNull(missed);
        ArgumentNullException.ThrowIfNull(envelope);
        MessagingStorageRules.AdmitInstant(observedAt, nameof(observedAt));
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumExamined, 1);

        var connection = MessagingStorageRules.Connection(transaction);
        var row = await LoadAsync(connection, transaction, key, cancellationToken);
        if (!string.Equals(row.Definition, Define(calendar, missed), StringComparison.Ordinal))
            throw new InvalidOperationException(
                "The retained recurrence calendar or missed-occurrence policy differs. Stop this generation and register a new one."
            );

        var cursor = RecurrenceCursor.Read(row.Progress);
        if (row.State != RecurringIntentState.Active)
            return new(0, 0, false);

        var advance = RecurrencePlanner.Advance(
            cursor,
            calendar,
            missed,
            observedAt,
            maximumExamined,
            cancellationToken
        );
        foreach (var dueAt in advance.Due)
            await StageAsync(transaction, key, dueAt, envelope, cancellationToken);

        await UpdateAsync(
            connection,
            transaction,
            key,
            row with
            {
                Progress = advance.Cursor.Write(),
            },
            cancellationToken
        );
        return new(advance.Due.Count, advance.Examined, advance.MoreWork);
    }

    /// <summary>Ends planning and suppresses up to <paramref name="maximum"/> pending occurrences.
    /// Repeat until MoreWork is false.</summary>
    /// <remarks>
    /// A released occurrence cannot be recalled; its receiver checks whether the generation is still
    /// current. Stopping reads neither the calendar nor the progress. Where row policies let the
    /// role read pending occurrences but not update them, the call suppresses none of those and
    /// MoreWork stays true, so repeating it never ends.
    /// </remarks>
    /// <param name="transaction">The caller's open transaction, at the isolation the storage package
    /// requires.</param>
    /// <param name="key">The generation's complete identity.</param>
    /// <param name="maximum">The most occurrences to suppress, at least 1.</param>
    /// <param name="cancellationToken">Cancels the operation, including the wait for another holder
    /// where the driver supports it.</param>
    /// <returns>How many were suppressed and whether pending ones remain.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maximum"/> is less than
    /// 1.</exception>
    /// <exception cref="InvalidOperationException">No visible generation has the key.</exception>
    public async Task<RecurrenceStop> StopAsync(
        DbTransaction transaction,
        RecurringIntentKey key,
        int maximum,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximum, 1);

        var connection = MessagingStorageRules.Connection(transaction);
        var row = await LoadAsync(connection, transaction, key, cancellationToken);
        if (row.State == RecurringIntentState.Stopped)
            return new(0, false);

        var batch = await _dueIntents.SuppressPendingAsync(
            transaction,
            key.ScopeKey,
            key.Schedule,
            maximum,
            cancellationToken
        );
        await UpdateAsync(
            connection,
            transaction,
            key,
            row with
            {
                State = batch.MoreWork
                    ? RecurringIntentState.Stopping
                    : RecurringIntentState.Stopped,
            },
            cancellationToken
        );
        return new(batch.Suppressed, batch.MoreWork);
    }

    /// <summary>Inserts one generation, with a plain insert whose unique violation propagates.
    /// Refuses an ambient <c>System.Transactions</c> transaction first; any isolation is
    /// accepted.</summary>
    /// <param name="connection">The transaction's connection.</param>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="key">The generation's identity.</param>
    /// <param name="generation">The new row.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>A task that completes when the row is inserted.</returns>
    protected abstract Task InsertAsync(
        DbConnection connection,
        DbTransaction transaction,
        RecurringIntentKey key,
        RetainedRecurringIntent generation,
        CancellationToken cancellationToken
    );

    /// <summary>Locks the generation until the caller's transaction ends, waiting for another
    /// holder, and reads what that holder committed. Refuses first, before any statement, a
    /// transaction this database cannot do that with: an ambient <c>System.Transactions</c>
    /// transaction beside it, or an isolation the locking depends on.</summary>
    /// <param name="connection">The transaction's connection.</param>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="key">The generation's identity.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>The locked row, or null when none is visible.</returns>
    /// <exception cref="InvalidOperationException">The transaction is refused.</exception>
    protected abstract Task<RetainedRecurringIntent?> LockAsync(
        DbConnection connection,
        DbTransaction transaction,
        RecurringIntentKey key,
        CancellationToken cancellationToken
    );

    /// <summary>Writes the generation's progress and state, under the lock <see cref="LockAsync"/>
    /// took. The definition never changes.</summary>
    /// <param name="connection">The transaction's connection.</param>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="key">The generation's identity.</param>
    /// <param name="generation">The row after the operation.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>A task that completes when the row is updated.</returns>
    protected abstract Task UpdateAsync(
        DbConnection connection,
        DbTransaction transaction,
        RecurringIntentKey key,
        RetainedRecurringIntent generation,
        CancellationToken cancellationToken
    );

    // The retained definition. The calendar describes itself, so its text is opaque here.
    private static string Define(IRecurrenceCalendar calendar, MissedOccurrences missed) =>
        JsonSerializer.Serialize(
            new
            {
                Protocol = 1,
                Calendar = calendar.Descriptor,
                MissedPolicy = missed.Policy,
                CatchUpMaximum = missed.Maximum,
            }
        );

    private async Task<RetainedRecurringIntent> LoadAsync(
        DbConnection connection,
        DbTransaction transaction,
        RecurringIntentKey key,
        CancellationToken cancellationToken
    ) =>
        await LockAsync(connection, transaction, key, cancellationToken)
        ?? throw new InvalidOperationException(
            "The retained recurrence generation does not exist."
        );

    private async Task StageAsync(
        DbTransaction transaction,
        RecurringIntentKey key,
        DateTimeOffset dueAt,
        Func<RecurringOccurrence, OutgoingMessage> envelope,
        CancellationToken cancellationToken
    )
    {
        var occurrence = key.Occurrence(dueAt);
        var message = envelope(occurrence);
        if (message is null || message.MessageId != occurrence.MessageId)
            throw new InvalidOperationException(
                "The pure envelope factory must retain the supplied recurring delivery identity."
            );

        await _dueIntents.StageAsync(
            transaction,
            new(key.ScopeKey, key.Schedule, occurrence.OccurrenceId),
            dueAt,
            message,
            cancellationToken
        );
    }
}
