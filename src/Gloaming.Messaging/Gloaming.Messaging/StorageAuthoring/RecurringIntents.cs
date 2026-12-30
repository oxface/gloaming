using System.Data.Common;
using System.Text.Json;
using Gloaming.AdoNet.StorageAuthoring;

namespace Gloaming.Messaging.StorageAuthoring;

/// <summary>Registers, plans and stops the generations of recurring schedules in one table, on the
/// caller's transaction.</summary>
/// <remarks>
/// <para>
/// Occurrences are staged as the module's due intents. The object opens no connection and holds no
/// transaction.
/// </para>
/// <para>
/// The three operations are the same on every database and live here. Gloaming's database packages
/// derive this class with the statements of their database; it is not a supported extension point,
/// and its protected steps may change in any release together with those packages.
/// </para>
/// </remarks>
/// <typeparam name="TStore">The key naming the module's registration; also the due intents'
/// store key.</typeparam>
public abstract class RecurringIntents<TStore> : IRecurringIntents<TStore>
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

    /// <inheritdoc />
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

    /// <inheritdoc />
    public async Task<RecurrencePlan> PlanAsync(
        DbTransaction transaction,
        RecurringIntentKey key,
        IRecurrenceCalendar calendar,
        MissedOccurrences missed,
        DateTimeOffset observedAt,
        int maxExamined,
        IRecurrenceEnvelopeFactory envelopeFactory,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(calendar);
        ArgumentNullException.ThrowIfNull(missed);
        ArgumentNullException.ThrowIfNull(envelopeFactory);
        MessagingStorageRules.AdmitInstant(observedAt, nameof(observedAt));
        ArgumentOutOfRangeException.ThrowIfLessThan(maxExamined, 1);

        var row = await LoadAsync(transaction, key, cancellationToken);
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
            maxExamined,
            cancellationToken
        );
        foreach (var dueAt in advance.Due)
            await StageAsync(transaction, key, dueAt, envelopeFactory, cancellationToken);

        await UpdateAsync(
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

    /// <inheritdoc />
    public async Task<RecurrenceStop> StopAsync(
        DbTransaction transaction,
        RecurringIntentKey key,
        int maxCount,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);

        var row = await LoadAsync(transaction, key, cancellationToken);
        if (row.State == RecurringIntentState.Stopped)
            return new(0, false);

        var batch = await DatabaseCancellation.AwaitAndTranslateAsync(
            SuppressAsync(),
            cancellationToken
        );
        await UpdateAsync(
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

        // The due intents can be another store's, which can throw before it returns its task.
        async Task<DueIntentBatchSuppression> SuppressAsync() =>
            await _dueIntents.SuppressPendingAsync(
                transaction,
                key.ScopeKey,
                key.Schedule,
                maxCount,
                cancellationToken
            );
    }

    /// <summary>Inserts one generation, with a plain insert whose unique violation
    /// propagates.</summary>
    /// <remarks>Refuses an ambient <c>System.Transactions</c> transaction first; any isolation is
    /// accepted.</remarks>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="key">The generation's identity.</param>
    /// <param name="generation">The new row.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>A task that completes when the row is inserted.</returns>
    protected abstract Task InsertAsync(
        DbTransaction transaction,
        RecurringIntentKey key,
        RetainedRecurringIntent generation,
        CancellationToken cancellationToken
    );

    /// <summary>Locks the generation until the caller's transaction ends and reads it.</summary>
    /// <remarks>Waits for another holder and reads what that holder committed. Refuses first,
    /// before any statement, a transaction this database cannot do that with: an ambient
    /// <c>System.Transactions</c> transaction beside it, or an isolation the locking depends
    /// on.</remarks>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="key">The generation's identity.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>The locked row, or null when none is visible.</returns>
    /// <exception cref="InvalidOperationException">The transaction is refused.</exception>
    protected abstract Task<RetainedRecurringIntent?> LockAsync(
        DbTransaction transaction,
        RecurringIntentKey key,
        CancellationToken cancellationToken
    );

    /// <summary>Writes the generation's progress and state, under the lock <see cref="LockAsync"/>
    /// took.</summary>
    /// <remarks>The definition never changes. The update that writes the state
    /// <see cref="RecurringIntentState.Stopped"/> also writes the database's time as the time it
    /// stopped.</remarks>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="key">The generation's identity.</param>
    /// <param name="generation">The row after the operation.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>A task that completes when the row is updated.</returns>
    protected abstract Task UpdateAsync(
        DbTransaction transaction,
        RecurringIntentKey key,
        RetainedRecurringIntent generation,
        CancellationToken cancellationToken
    );

    // The stored definition. The calendar describes itself, so its text is opaque here.
    private static string Define(IRecurrenceCalendar calendar, MissedOccurrences missed) =>
        JsonSerializer.Serialize(
            new
            {
                Protocol = 1,
                Calendar = calendar.Descriptor,
                MissedPolicy = missed.Policy,
                CatchUpMax = missed.MaxCount,
            }
        );

    private async Task<RetainedRecurringIntent> LoadAsync(
        DbTransaction transaction,
        RecurringIntentKey key,
        CancellationToken cancellationToken
    ) =>
        await LockAsync(transaction, key, cancellationToken)
        ?? throw new InvalidOperationException(
            "The retained recurrence generation does not exist."
        );

    private async Task StageAsync(
        DbTransaction transaction,
        RecurringIntentKey key,
        DateTimeOffset dueAt,
        IRecurrenceEnvelopeFactory envelopeFactory,
        CancellationToken cancellationToken
    )
    {
        var occurrence = key.Occurrence(dueAt);
        var message = envelopeFactory.Create(occurrence);
        if (message is null || message.MessageId != occurrence.MessageId)
            throw new InvalidOperationException(
                "The pure envelope factory must retain the supplied recurring delivery identity."
            );

        await DatabaseCancellation.AwaitAndTranslateAsync(
            StageOccurrenceAsync(),
            cancellationToken
        );

        async Task StageOccurrenceAsync() =>
            await _dueIntents.StageAsync(
                transaction,
                new(key.ScopeKey, key.Schedule, occurrence.OccurrenceId),
                dueAt,
                message,
                cancellationToken
            );
    }
}
