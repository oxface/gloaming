using System.Data.Common;
using Gloaming.AdoNet.StorageAuthoring;

namespace Gloaming.Messaging.Sqlite;

/// <summary>Deletes released and suppressed due intents from a SQLite table, only when the consumer
/// calls it.</summary>
public static class SqliteDueIntentRetention
{
    /// <summary>Deletes at most one bounded batch of released and suppressed occurrences in an
    /// exact scope, on the caller's transaction.</summary>
    /// <remarks>
    /// A cutoff in the future is not refused: it deletes every released and suppressed
    /// occurrence of the scope, batch by batch. The cutoff compares the database time at which
    /// the occurrence was released or suppressed, not its due instant, at whole milliseconds,
    /// rounded down. Pending occurrences are kept however old they are. After deletion the occurrence
    /// key and delivery identity can be staged again, and suppression reports the occurrence missing.
    /// The delete takes the database write lock; the caller commits, and deletion takes effect then.
    /// </remarks>
    /// <param name="transaction">The caller's open transaction.</param>
    /// <param name="table">The due-intent table.</param>
    /// <param name="scopeKey">The exact scope whose released and suppressed occurrences are
    /// deleted.</param>
    /// <param name="closedBefore">Deletes occurrences released or suppressed before this
    /// instant.</param>
    /// <param name="batchSize">The most rows to delete, from 1 through 1000.</param>
    /// <param name="cancellationToken">Cancels the statements.</param>
    /// <returns>The number of rows deleted in the transaction.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The batch size is out of range.</exception>
    /// <exception cref="ArgumentException">The scope is one that
    /// <see cref="MessagingStorageRules.AdmitKey"/> refuses.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed; the driver's exception, if it threw one, is the inner exception. SQLite doesn't
    /// interrupt a wait for a lock: there this exception comes only when the lock is released or
    /// the command timeout passes, and the call has then written nothing. A call that gets the lock
    /// can also complete normally.</exception>
    /// <exception cref="InvalidOperationException">The transaction has ended, or an ambient
    /// transaction is current.</exception>
    public static async Task<int> DeleteClosedBatchAsync(
        DbTransaction transaction,
        StorageTable table,
        string scopeKey,
        DateTimeOffset closedBefore,
        int batchSize,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        MessagingStorageRules.AdmitKey(scopeKey, nameof(scopeKey));
        MessagingStorageRules.AdmitRetentionBatchSize(batchSize);

        string quoted = SqliteSql.Quote(table);
        DriverTransaction.RequireOpen(transaction, "Due-intent retention");

        // Only a released or suppressed occurrence has a closing time (ck_due_intent_closed).
        await using var command = SqliteSql.Command(
            transaction,
            $"""
            DELETE FROM {quoted}
            WHERE rowid IN (
                SELECT rowid FROM {quoted}
                WHERE scope_key = @scope AND closed_at < @cutoff
                ORDER BY closed_at, schedule_id, occurrence_id LIMIT @batch
            )
            """
        );
        SqliteSql.Parameter(command, "scope", scopeKey);
        SqliteSql.Parameter(command, "cutoff", closedBefore);
        SqliteSql.Parameter(command, "batch", batchSize);
        return await DatabaseCancellation.ExecuteNonQueryAsync(command, cancellationToken);
    }
}
