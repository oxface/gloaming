using System.Data.Common;
using Gloaming.AdoNet.StorageAuthoring;

namespace Gloaming.Messaging.Sqlite;

/// <summary>Deletes old processed deliveries from a SQLite inbox table, only when the consumer
/// calls it.</summary>
/// <remarks>A deleted delivery is no longer recognized as a duplicate.</remarks>
public static class SqliteInboxRetention
{
    /// <summary>Deletes one bounded batch of processed receipts in an exact subscription and producer
    /// lane, on the caller's transaction.</summary>
    /// <remarks>
    /// A cutoff in the future is not refused: it deletes every processed receipt of the lane,
    /// batch by batch, and a redelivered message then runs its handler again. The cutoff
    /// compares at whole milliseconds, rounded down. Pending and dead-lettered work is kept.
    /// After deletion an old delivery can queue and execute again. The delete takes the
    /// database write lock; the caller commits, and deletion takes effect then.
    /// </remarks>
    /// <param name="transaction">The caller's open transaction.</param>
    /// <param name="table">The inbox table.</param>
    /// <param name="subscriptionKey">The exact subscription.</param>
    /// <param name="producerKey">The exact producer.</param>
    /// <param name="processedBefore">Deletes receipts processed before this instant.</param>
    /// <param name="batchSize">The most rows to delete, from 1 through 1000.</param>
    /// <param name="cancellationToken">Cancels the statements.</param>
    /// <returns>The number of rows deleted in the transaction.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The batch size is out of range.</exception>
    /// <exception cref="ArgumentException">A key is one that
    /// <see cref="MessagingStorageRules.AdmitKey"/> refuses.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed; the driver's exception, if it threw one, is the inner exception. SQLite doesn't
    /// interrupt a wait for a lock: there this exception comes only when the lock is released or
    /// the command timeout passes, and the call has then written nothing. A call that gets the lock
    /// can also complete normally.</exception>
    /// <exception cref="InvalidOperationException">The transaction has ended, or an ambient
    /// transaction is current.</exception>
    public static async Task<int> DeleteProcessedBatchAsync(
        DbTransaction transaction,
        StorageTable table,
        string subscriptionKey,
        string producerKey,
        DateTimeOffset processedBefore,
        int batchSize,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        MessagingStorageRules.AdmitKey(subscriptionKey, nameof(subscriptionKey));
        MessagingStorageRules.AdmitKey(producerKey, nameof(producerKey));
        MessagingStorageRules.AdmitRetentionBatchSize(batchSize);

        string quoted = SqliteSql.Quote(table);
        DriverTransaction.RequireOpen(transaction, "Inbox retention");

        await using var command = SqliteSql.Command(
            transaction,
            $"""
            DELETE FROM {quoted}
            WHERE rowid IN (
                SELECT rowid FROM {quoted}
                WHERE subscription_key = @subscription AND producer_key = @producer
                    AND processed_at < @cutoff AND dead_lettered_at IS NULL
                ORDER BY processed_at, message_id LIMIT @batch
            )
            """
        );
        SqliteSql.Parameter(command, "subscription", subscriptionKey);
        SqliteSql.Parameter(command, "producer", producerKey);
        SqliteSql.Parameter(command, "cutoff", processedBefore);
        SqliteSql.Parameter(command, "batch", batchSize);
        return await DatabaseCancellation.ExecuteNonQueryAsync(command, cancellationToken);
    }
}
