using System.Data.Common;

namespace Gloaming.Messaging.Sqlite;

/// <summary>Explicit SQLite maintenance that expires retained processed-receipt evidence.</summary>
public static class SqliteInboxRetention
{
    /// <summary>Deletes one bounded batch of processed receipts in an exact subscription and producer
    /// lane, on the caller's transaction.</summary>
    /// <remarks>
    /// The cutoff must not be in the database's future, and compares at whole milliseconds, rounded
    /// down. Pending and dead-lettered work is kept. After deletion an old delivery can queue and
    /// execute again. The delete takes the database write lock; the caller commits, and deletion takes
    /// effect then.
    /// </remarks>
    /// <param name="transaction">The caller's open transaction.</param>
    /// <param name="table">The inbox table.</param>
    /// <param name="subscriptionKey">The exact subscription.</param>
    /// <param name="producerKey">The exact producer.</param>
    /// <param name="processedBefore">Deletes receipts processed before this instant.</param>
    /// <param name="batchSize">The most rows to delete, from 1 through 1000.</param>
    /// <param name="cancellationToken">Cancels the statements.</param>
    /// <returns>The number of rows deleted in the transaction.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The batch size is out of range, or the cutoff is in
    /// the database's future.</exception>
    /// <exception cref="ArgumentException">A key is one that
    /// <see cref="MessagingStorageRules.AdmitKey"/> refuses.</exception>
    /// <exception cref="InvalidOperationException">An ambient transaction exists.</exception>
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
        ArgumentNullException.ThrowIfNull(table);
        MessagingStorageRules.AdmitKey(subscriptionKey, nameof(subscriptionKey));
        MessagingStorageRules.AdmitKey(producerKey, nameof(producerKey));
        MessagingStorageRules.AdmitRetentionBatchSize(batchSize);

        string quoted = SqliteSql.Quote(table);
        cancellationToken.ThrowIfCancellationRequested();
        SqliteSql.RequireTransaction(transaction, "Inbox retention");
        await SqliteMaintenance.RequirePastAsync(
            transaction,
            processedBefore,
            nameof(processedBefore),
            cancellationToken
        );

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
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
