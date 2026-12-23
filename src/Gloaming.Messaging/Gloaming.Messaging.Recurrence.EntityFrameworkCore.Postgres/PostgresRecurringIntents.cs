using System.Data.Common;

namespace Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres;

/// <summary>Retained recurring generations in one table, whose occurrences are staged as the module's due intents, on the caller's transaction.</summary>
/// <remarks>
/// Every operation writes the generation and its occurrences at once and never commits, so its
/// result is provisional until the caller commits. When an operation throws, roll the transaction
/// back. Registration accepts any isolation; planning and stopping require ReadCommitted, because
/// they decide on what a transaction they waited for committed. An EF caller passes
/// <c>GetDbTransaction()</c> of its context's transaction. The object opens no connection, so it can
/// be constructed directly or registered with
/// <see cref="PostgresRecurrenceServiceCollectionExtensions.AddPostgresRecurrence{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's registration; also the due intents' store key.</typeparam>
public sealed class PostgresRecurringIntents<TStore>
{
    private readonly RecurrenceStorage _storage;
    private readonly IDueIntents<TStore> _dueIntents;

    /// <summary>Binds the operations to their table without opening a connection.</summary>
    /// <param name="table">The generation table, created from
    /// <see cref="PostgresRecurrenceSchema.CreateRecurringIntentTableSql"/>.</param>
    /// <param name="dueIntents">The module's due intents in the same database, which occurrences are
    /// staged into and suppressed in.</param>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes.</exception>
    public PostgresRecurringIntents(StorageTable table, IDueIntents<TStore> dueIntents)
    {
        ArgumentNullException.ThrowIfNull(dueIntents);

        _storage = new(table);
        _dueIntents = dueIntents;
    }

    /// <summary>Inserts a new active generation without planning it.</summary>
    /// <remarks>A retained key cannot be reused: the insert then fails with the driver's
    /// unique-violation exception. Consumers stop a superseded generation and select current
    /// relevance in their own business row; other generations do not implicitly deactivate
    /// it.</remarks>
    /// <param name="transaction">The caller's open transaction.</param>
    /// <param name="key">The generation's complete identity.</param>
    /// <param name="definition">The calendar and missed-occurrence policy to retain.</param>
    /// <param name="cancellationToken">Cancels the insert.</param>
    /// <returns>A task that completes when the row is inserted in the transaction.</returns>
    public async Task RegisterAsync(
        DbTransaction transaction,
        RecurringIntentKey key,
        RecurrenceDefinition definition,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(definition);

        await _storage.InsertAsync(
            transaction,
            key,
            RecurringIntentRecord.From(definition),
            cancellationToken
        );
    }

    /// <summary>Locks one generation, checks its exact definition, stages its next occurrences as due intents and writes its progress.</summary>
    /// <remarks>An observation earlier than the retained one plans at the retained one.</remarks>
    /// <param name="transaction">The caller's open ReadCommitted transaction.</param>
    /// <param name="key">The generation's complete identity.</param>
    /// <param name="definition">The definition the generation was registered with.</param>
    /// <param name="observedAt">The caller's current instant, in UTC at whole microseconds.</param>
    /// <param name="maximumExamined">The most elapsed occurrences to step through, at least 1.</param>
    /// <param name="envelope">A pure factory that returns an envelope with the supplied delivery ID.</param>
    /// <param name="cancellationToken">Cancels the operation, including the wait for another holder.</param>
    /// <returns>What was staged and whether another call has work left.</returns>
    /// <exception cref="InvalidOperationException">No visible generation has the key, its retained definition differs, or the factory changed the delivery ID.</exception>
    /// <exception cref="InvalidDataException">The retained progress is unreadable; nothing is written.</exception>
    public async Task<RecurrencePlan> PlanAsync(
        DbTransaction transaction,
        RecurringIntentKey key,
        RecurrenceDefinition definition,
        DateTimeOffset observedAt,
        int maximumExamined,
        Func<RecurringOccurrence, OutgoingMessage> envelope,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(envelope);
        RecurrenceDefinition.RequireInstant(observedAt);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumExamined, 1);

        var row = await _storage.LockAsync(transaction, key, cancellationToken);
        if (!string.Equals(row.Definition, definition.Descriptor, StringComparison.Ordinal))
            throw new InvalidOperationException(
                "The retained recurrence definition, evaluator or rule version differs. Stop it and explicitly select a new generation."
            );

        // Decisions depend only on the highest observation, so a trailing clock plans at the
        // retained one and never moves it back.
        var cursor = row.Cursor();
        if (cursor.Observed is { } previous && previous > observedAt)
            observedAt = previous;

        if (row.State != RecurringIntentState.Active)
            return new(0, 0, false);

        int staged = 0;
        int examined = 0;
        cursor = cursor with { Observed = observedAt };
        if (cursor.Armed is { } armed && armed <= observedAt)
            cursor = cursor with { Armed = null };

        if (cursor.Armed is null)
        {
            if (definition.Missed.Kind == 1 && cursor.Next is { } skipped && skipped <= observedAt)
                cursor = cursor with { Next = definition.Next(observedAt) };

            if (definition.Missed.Kind == 2)
            {
                if (cursor.Window is null && cursor.Next is { } first && first <= observedAt)
                    cursor = cursor with { Window = observedAt };

                if (cursor.Window is { } cutoff)
                {
                    while (cursor.Next is { } next && next <= cutoff && examined < maximumExamined)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        examined++;
                        cursor = cursor with { Candidate = next, Next = definition.Next(next) };
                    }

                    if (cursor.Next is null || cursor.Next > cutoff)
                    {
                        if (cursor.Candidate is { } candidate)
                            await StageAsync(candidate);

                        cursor = cursor with { Window = null, Candidate = null };
                    }
                }
            }
            else if (definition.Missed.Kind == 3)
            {
                while (
                    cursor.Next is { } next
                    && next <= observedAt
                    && staged < definition.Missed.Maximum
                    && examined < maximumExamined
                )
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    examined++;
                    await StageAsync(next);
                    cursor = cursor with { Next = definition.Next(next) };
                }
            }

            // One future occurrence is armed only after this backlog window completes.
            // Repeated early polls preserve that occurrence instead of walking into the future.
            if (
                cursor.Window is null
                && cursor.Next is { } future
                && future > observedAt
                && staged < definition.Missed.Maximum
            )
            {
                await StageAsync(future);
                cursor = cursor with { Armed = future, Next = definition.Next(future) };
            }
        }

        await _storage.UpdateAsync(
            transaction,
            key,
            row with
            {
                Progress = RecurringIntentRecord.Write(cursor),
            },
            cancellationToken
        );
        return new(
            staged,
            examined,
            cursor.Window is not null || cursor.Armed is null && cursor.Next is not null
        );

        async Task StageAsync(DateTimeOffset dueAt)
        {
            var occurrence = new RecurringOccurrence(
                key.Identity("delivery", dueAt),
                key.Identity("occurrence", dueAt),
                dueAt
            );
            var message = envelope(occurrence);
            if (message is null || message.MessageId != occurrence.MessageId)
                throw new InvalidOperationException(
                    "The pure envelope factory must retain the supplied recurring delivery identity."
                );

            await _dueIntents.StageAsync(
                transaction,
                new(key.ScopeKey, key.Identity("finite-schedule"), occurrence.OccurrenceId),
                dueAt,
                message,
                cancellationToken
            );
            staged++;
        }
    }

    /// <summary>Disables planning and suppresses up to <paramref name="maximum"/> pending occurrences. Repeat until MoreWork is false.</summary>
    /// <remarks>Released work is irrevocable; the receiver checks current consumer-owned generation/relevance.
    /// Under row-level security that lets the role select pending occurrences but not update them, it
    /// suppresses none of those and MoreWork stays true, so repeating it never ends.</remarks>
    /// <param name="transaction">The caller's open ReadCommitted transaction.</param>
    /// <param name="key">The generation's complete identity.</param>
    /// <param name="maximum">The most occurrences to suppress, at least 1.</param>
    /// <param name="cancellationToken">Cancels the operation, including the wait for another holder.</param>
    /// <returns>How many were suppressed and whether pending ones remain.</returns>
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

        var row = await _storage.LockAsync(transaction, key, cancellationToken);
        if (row.State == RecurringIntentState.Stopped)
            return new(0, false);

        var batch = await _dueIntents.SuppressPendingAsync(
            transaction,
            key.ScopeKey,
            key.Identity("finite-schedule"),
            maximum,
            cancellationToken
        );
        await _storage.UpdateAsync(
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
}
