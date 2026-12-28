using System.Data.Common;

namespace Gloaming.Messaging.SqlServer;

/// <summary>Deletes old processed deliveries from a SQL Server inbox table, only when the consumer
/// calls it.</summary>
/// <remarks>A deleted delivery is no longer recognized as a duplicate.</remarks>
public static class SqlServerInboxRetention
{
    /// <summary>Deletes one bounded batch of processed receipts in an exact subscription and producer
    /// lane, on the caller's transaction.</summary>
    /// <remarks>
    /// A cutoff in the future is not refused: it deletes every processed receipt of the lane,
    /// batch by batch, and a redelivered message then runs its handler again. Pending and
    /// dead-lettered work is kept. After deletion an old delivery can queue and execute again.
    /// The caller commits; deletion takes effect then. SQL Server permissions apply, not EF
    /// query filters. Concurrent calls can wait and return fewer rows; zero is not an
    /// exhaustion guarantee.
    /// </remarks>
    /// <param name="transaction">The caller's open ReadCommitted transaction.</param>
    /// <param name="table">The inbox table.</param>
    /// <param name="subscriptionKey">The exact subscription.</param>
    /// <param name="producerKey">The exact producer.</param>
    /// <param name="processedBefore">Deletes receipts processed before this instant.</param>
    /// <param name="batchSize">The most rows to delete, from 1 through 1000.</param>
    /// <param name="cancellationToken">Cancels the statements.</param>
    /// <returns>The number of rows deleted in the transaction.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The batch size is out of range.</exception>
    /// <exception cref="ArgumentException">A name in <paramref name="table"/> is longer than 128
    /// characters, or a key is one that <see cref="MessagingStorageRules.AdmitKey"/>
    /// refuses.</exception>
    /// <exception cref="InvalidOperationException">The transaction has ended or is not
    /// ReadCommitted, or an ambient transaction is current.</exception>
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

        string quoted = SqlServerSql.Quote(table);
        SqlServerSql.RequireTransaction(transaction, "Inbox retention", readCommitted: true);
        processedBefore = processedBefore.ToUniversalTime();

        // Only the rows to delete may be locked, as in the outbox: a scan of the clustered index waits
        // for open intakes and processing steps, and deadlocks with an intake over a page. The seek
        // names ix_processed because the primary key starts with the same two keys and holds the
        // pending deliveries too.
        await using var command = SqlServerSql.Command(
            transaction,
            $"""
            WITH candidates AS (
                SELECT TOP (@batch) * FROM {quoted}
                    WITH (ROWLOCK, FORCESEEK(ix_processed(subscription_key, producer_key, processed_at)))
                WHERE subscription_key = @subscription AND producer_key = @producer
                    AND processed_at < @cutoff AND dead_lettered_at IS NULL
                ORDER BY processed_at, message_id
            )
            DELETE FROM candidates
            """
        );
        SqlServerSql.Parameter(command, "subscription", subscriptionKey);
        SqlServerSql.Parameter(command, "producer", producerKey);
        SqlServerSql.Parameter(command, "cutoff", processedBefore);
        SqlServerSql.Parameter(command, "batch", batchSize);
        return await SqlServerSql.ExecuteCountAsync(command, cancellationToken);
    }
}
