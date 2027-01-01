using System.Data.Common;

namespace Gloaming.Messaging;

/// <summary>Registers, plans and stops the generations of one owning module's recurring
/// schedules.</summary>
/// <remarks>
/// Planning stages each occurrence as one of the module's due intents. Every operation writes the
/// generation and its occurrences at once on the caller's open transaction and never commits, so
/// its result is provisional until the caller commits. Commit only when every write in the
/// transaction succeeded; when an operation throws, roll the transaction back. Nothing runs
/// by itself: the caller supplies the current instant and repeats the planning, or registers the
/// optional Hosting worker, which does. An EF caller begins the
/// transaction through its context and passes <c>GetDbTransaction()</c>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's registration, such as its EF context type;
/// also the due intents' store key. It is never resolved to a store.</typeparam>
public interface IRecurringIntents<TStore>
{
    /// <summary>Inserts a new active generation without planning it.</summary>
    /// <remarks>The key of a stored generation cannot be reused: the insert then fails with the
    /// driver's unique-violation exception. Registering another generation does not stop an earlier
    /// one; the consumer stops it and selects the current one in its own business row.</remarks>
    /// <param name="transaction">The caller's open transaction.</param>
    /// <param name="key">The generation's complete identity.</param>
    /// <param name="calendar">When occurrences are due. Its descriptor is stored.</param>
    /// <param name="missed">What planning does with occurrences that already passed. It is stored
    /// with the calendar.</param>
    /// <param name="cancellationToken">Cancels the insert.</param>
    /// <returns>A task that completes when the row is inserted in the transaction.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed; the driver's exception, if it threw one, is the inner exception. SQLite doesn't
    /// interrupt a wait for a lock: there this exception comes only when the lock is released or
    /// the command timeout passes, and the call has then written nothing. A call that gets the lock
    /// can also complete normally.</exception>
    /// <exception cref="InvalidOperationException">The calendar answered with an instant not after
    /// the one given, with an offset other than zero or with a fraction of a microsecond; nothing
    /// is inserted. Also when an ambient transaction is current or the transaction has
    /// ended.</exception>
    Task RegisterAsync(
        DbTransaction transaction,
        RecurringIntentKey key,
        IRecurrenceCalendar calendar,
        MissedOccurrences missed,
        CancellationToken cancellationToken = default
    );

    /// <summary>Locks one generation, stages its next occurrences as due intents and writes its
    /// progress.</summary>
    /// <remarks>An <paramref name="observedAt"/> earlier than the latest instant the generation was
    /// planned at counts as that latest instant. A stopping or stopped generation plans
    /// nothing.</remarks>
    /// <param name="transaction">The caller's open transaction, at the isolation the storage package
    /// requires.</param>
    /// <param name="key">The generation's complete identity.</param>
    /// <param name="calendar">The calendar the generation was registered with.</param>
    /// <param name="missed">The policy the generation was registered with.</param>
    /// <param name="observedAt">The caller's current instant, in UTC at whole microseconds.</param>
    /// <param name="maxExamined">The most elapsed occurrences to step through, at least
    /// 1.</param>
    /// <param name="envelopeFactory">Creates the message of each occurrence that the call
    /// stages.</param>
    /// <param name="cancellationToken">Cancels the operation, including the wait for another holder
    /// where the driver supports it.</param>
    /// <returns>What was staged and whether another call has work left.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed. What the driver threw because of it is the inner exception, and so is what the
    /// module's due intents ended with after the cancellation, when that was a cancellation of
    /// another token or had a <see cref="DbException"/> in its chain. Roll the transaction back:
    /// occurrences can already be staged in it. SQLite doesn't interrupt a wait for a lock: there
    /// the call ends only when the lock is released or the command timeout passes.</exception>
    /// <exception cref="ArgumentException"><paramref name="observedAt"/> has an offset or a fraction
    /// of a microsecond.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxExamined"/> is less than
    /// 1.</exception>
    /// <exception cref="InvalidOperationException">No visible generation has the key, its stored
    /// calendar or policy differs, the calendar answered with an instant not after the one given,
    /// with an offset other than zero or with a fraction of a microsecond, or the factory returned
    /// a null message or changed the message ID. Also when an ambient transaction is current, the
    /// transaction has ended, or its isolation is not the one the storage package
    /// requires.</exception>
    /// <exception cref="InvalidDataException">The stored progress is unreadable; nothing is
    /// written.</exception>
    /// <exception cref="System.Text.Json.JsonException">A message's payload is longer than the due
    /// intents' budget.</exception>
    Task<RecurrencePlan> PlanAsync(
        DbTransaction transaction,
        RecurringIntentKey key,
        IRecurrenceCalendar calendar,
        MissedOccurrences missed,
        DateTimeOffset observedAt,
        int maxExamined,
        IRecurrenceEnvelopeFactory envelopeFactory,
        CancellationToken cancellationToken = default
    );

    /// <summary>Ends planning and suppresses up to <paramref name="maxCount"/> pending
    /// occurrences.</summary>
    /// <remarks>
    /// Repeat until MoreWork is false. A released occurrence cannot be recalled; its receiver
    /// checks whether the generation is still current. Stopping reads neither the calendar nor the
    /// progress. Where row policies let the role read pending occurrences but not update them, the
    /// call suppresses none of those and MoreWork stays true, so repeating it never ends.
    /// </remarks>
    /// <param name="transaction">The caller's open transaction, at the isolation the storage package
    /// requires.</param>
    /// <param name="key">The generation's complete identity.</param>
    /// <param name="maxCount">The most occurrences to suppress, at least 1.</param>
    /// <param name="cancellationToken">Cancels the operation, including the wait for another holder
    /// where the driver supports it.</param>
    /// <returns>How many were suppressed and whether pending ones remain.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed. What the driver threw because of it is the inner exception, and so is what the
    /// module's due intents ended with after the cancellation, when that was a cancellation of
    /// another token or had a <see cref="DbException"/> in its chain. Roll the transaction back:
    /// occurrences can already be suppressed in it. SQLite doesn't interrupt a wait for a lock:
    /// there the call ends only when the lock is released or the command timeout
    /// passes.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxCount"/> is less than
    /// 1.</exception>
    /// <exception cref="InvalidOperationException">No visible generation has the key. Also when an
    /// ambient transaction is current, the transaction has ended, or its isolation is not the one
    /// the storage package requires.</exception>
    Task<RecurrenceStop> StopAsync(
        DbTransaction transaction,
        RecurringIntentKey key,
        int maxCount,
        CancellationToken cancellationToken = default
    );
}
