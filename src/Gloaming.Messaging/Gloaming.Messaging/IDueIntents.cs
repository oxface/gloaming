using System.Data.Common;

namespace Gloaming.Messaging;

/// <summary>Stores one owning module's messages that are due later, for release into its outbox or
/// suppression.</summary>
/// <remarks>
/// The caller stages each message with its due instant, can suppress it while it is pending and
/// releases the due ones into the module's outbox. Every operation writes at once on the caller's
/// open transaction and never commits, so its result is provisional until the caller commits.
/// Commit only when every write in the transaction succeeded; when an operation throws, roll the
/// transaction back. Nothing runs by itself: the caller supplies the due instants and release
/// cutoffs, and repeats the release, or registers the optional Hosting worker, which does. The database's clock supplies only the time an occurrence was
/// released or suppressed, which retention compares. An EF caller begins the transaction through
/// its context and passes <c>GetDbTransaction()</c>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's registration, such as its EF context type.
/// It is never resolved to a store.</typeparam>
public interface IDueIntents<TStore>
{
    /// <summary>Inserts one pending occurrence with its complete outgoing envelope.</summary>
    /// <remarks>A stored occurrence key or message ID cannot be reused: the insert then
    /// fails with the driver's unique-violation exception. The store bounds the payload's size with
    /// its own budget, <see cref="Gloaming.Json.JsonAdmission.DefaultMaxBytes"/> unless
    /// configured otherwise.</remarks>
    /// <param name="transaction">The caller's open transaction.</param>
    /// <param name="key">The occurrence's complete identity.</param>
    /// <param name="dueAt">The first instant release can select it, in UTC at whole
    /// microseconds.</param>
    /// <param name="message">The message to release unchanged.</param>
    /// <param name="cancellationToken">Cancels the insert.</param>
    /// <returns>A task that completes when the row is inserted in the transaction.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed; the driver's exception, if it threw one, is the inner exception. SQLite doesn't
    /// interrupt a wait for a lock: there this exception comes only when the lock is released or
    /// the command timeout passes, and the call has then written nothing. A call that gets the lock
    /// can also complete normally.</exception>
    /// <exception cref="InvalidOperationException">An ambient transaction is current or the
    /// transaction has ended.</exception>
    /// <exception cref="ArgumentException"><paramref name="dueAt"/> has an offset or a fraction of a
    /// microsecond; nothing is written.</exception>
    /// <exception cref="System.Text.Json.JsonException">The payload's JSON text is longer than the
    /// store's budget; nothing is written.</exception>
    Task StageAsync(
        DbTransaction transaction,
        DueIntentKey key,
        DateTimeOffset dueAt,
        OutgoingMessage message,
        CancellationToken cancellationToken = default
    );

    /// <summary>Suppresses one occurrence if it is still pending.</summary>
    /// <remarks>Waits for a release or suppression that holds it. A released message cannot be
    /// recalled. Decides by key and state and never reads the envelope.</remarks>
    /// <param name="transaction">The caller's open transaction, at the isolation the storage package
    /// requires.</param>
    /// <param name="key">The occurrence's complete identity.</param>
    /// <param name="cancellationToken">Cancels the operation, including the wait where the driver
    /// supports it.</param>
    /// <returns>What the operation found, and whether it suppressed the occurrence.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed; the driver's exception, if it threw one, is the inner exception. SQLite doesn't
    /// interrupt a wait for a lock: there this exception comes only when the lock is released or
    /// the command timeout passes, and the call has then written nothing.</exception>
    /// <exception cref="InvalidOperationException">An ambient transaction is current, the
    /// transaction has ended, or its isolation is not the one the storage package
    /// requires.</exception>
    /// <exception cref="InvalidDataException">The stored state of the occurrence is not a known
    /// one; nothing is written.</exception>
    Task<DueIntentSuppression> SuppressAsync(
        DbTransaction transaction,
        DueIntentKey key,
        CancellationToken cancellationToken = default
    );

    /// <summary>Suppresses up to <paramref name="maxCount"/> pending occurrences of one schedule,
    /// earliest first.</summary>
    /// <remarks>
    /// Waits for releases that hold them. Every suppressed row stays locked until the caller's
    /// transaction ends, so a large <paramref name="maxCount"/> holds up other writers of those
    /// rows. Where row policies let the role read pending occurrences but not update them, the call
    /// suppresses none of those and still reports that pending ones remain, so repeating it never
    /// ends.
    /// </remarks>
    /// <param name="transaction">The caller's open transaction, at the isolation the storage package
    /// requires.</param>
    /// <param name="scopeKey">The occurrences' scope.</param>
    /// <param name="scheduleId">The occurrences' schedule.</param>
    /// <param name="maxCount">The most occurrences to suppress, at least 1.</param>
    /// <param name="cancellationToken">Cancels the operation, including the wait where the driver
    /// supports it.</param>
    /// <returns>How many were suppressed and whether pending ones remain.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed; the driver's exception, if it threw one, is the inner exception. Roll the
    /// transaction back: occurrences can already be suppressed in it. SQLite doesn't interrupt a
    /// wait for a lock: there the call ends only when the lock is released or the command timeout
    /// passes.</exception>
    /// <exception cref="InvalidOperationException">An ambient transaction is current, the
    /// transaction has ended, or its isolation is not the one the storage package
    /// requires.</exception>
    /// <exception cref="ArgumentException"><paramref name="scopeKey"/> is one that
    /// <see cref="MessagingStorageRules.AdmitKey"/> refuses, or <paramref name="scheduleId"/> is
    /// empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxCount"/> is less than
    /// 1.</exception>
    Task<DueIntentBatchSuppression> SuppressPendingAsync(
        DbTransaction transaction,
        string scopeKey,
        Guid scheduleId,
        int maxCount,
        CancellationToken cancellationToken = default
    );

    /// <summary>Copies up to <paramref name="maxCount"/> eligible envelopes of one scope into the
    /// module's outbox and marks their occurrences released, in the same transaction.</summary>
    /// <remarks>
    /// Selects pending occurrences due at or before <paramref name="cutoff"/> in order of due
    /// instant, schedule and occurrence. The envelope is copied inside the database: it is not
    /// rebuilt, and the outbox's payload budget is not applied again. Where the database locks
    /// rows, occurrences another transaction holds are skipped, so a short or empty batch doesn't
    /// prove that none is left. A message ID the outbox already holds fails the call with the
    /// driver's unique-violation exception. Every released row stays locked until the caller's
    /// transaction ends and every message ID is returned in memory, so <paramref name="maxCount"/>
    /// bounds both.
    /// </remarks>
    /// <param name="transaction">The caller's open transaction, at the isolation the storage package
    /// requires.</param>
    /// <param name="scopeKey">The scope to release.</param>
    /// <param name="cutoff">The latest eligible due instant, in UTC at whole microseconds.</param>
    /// <param name="maxCount">The most occurrences to release, at least 1.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The message IDs enqueued, in release order.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed; the driver's exception, if it threw one, is the inner exception. SQLite doesn't
    /// interrupt a wait for a lock: there this exception comes only when the lock is released or
    /// the command timeout passes, and the call has then written nothing. A call that gets the lock
    /// can also complete normally.</exception>
    /// <exception cref="InvalidOperationException">An ambient transaction is current, the
    /// transaction has ended, or its isolation is not the one the storage package
    /// requires.</exception>
    /// <exception cref="ArgumentException"><paramref name="scopeKey"/> is one that
    /// <see cref="MessagingStorageRules.AdmitKey"/> refuses, or <paramref name="cutoff"/> has an
    /// offset or a fraction of a microsecond.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxCount"/> is less than
    /// 1.</exception>
    /// <exception cref="InvalidDataException">The stored message ID of a selected occurrence
    /// can't be read, which can happen only where the database stores it as text. The envelopes can
    /// already be copied, so roll the transaction back. Every release that selects that occurrence
    /// throws until its row is corrected or removed.</exception>
    Task<IReadOnlyList<Guid>> ReleaseAsync(
        DbTransaction transaction,
        string scopeKey,
        DateTimeOffset cutoff,
        int maxCount,
        CancellationToken cancellationToken = default
    );
}
