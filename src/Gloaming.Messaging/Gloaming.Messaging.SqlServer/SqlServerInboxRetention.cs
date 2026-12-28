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
    /// query filters.
    /// <para>
    /// A batch takes the oldest receipts that no other transaction holds. It passes a held one,
    /// such as one that an open intake or another cleaner has locked, without waiting, and goes on
    /// to the next. A result smaller than <paramref name="batchSize"/>, zero included, therefore
    /// means that no other receipt was free, not that none is left. Repeat the call while a batch
    /// comes back full, and leave the rest to the next scheduled run: repeated at once, the call
    /// would pass the same receipts.
    /// </para>
    /// <para>
    /// The deletion also locks the receipt's entry in every index that you added. It waits while
    /// another transaction holds that entry, or a lock on a whole page or table.
    /// </para>
    /// </remarks>
    /// <param name="transaction">The caller's open ReadCommitted transaction.</param>
    /// <param name="table">The inbox table.</param>
    /// <param name="subscriptionKey">The exact subscription.</param>
    /// <param name="producerKey">The exact producer.</param>
    /// <param name="processedBefore">Deletes receipts processed before this instant.</param>
    /// <param name="batchSize">The most rows to delete, from 1 through 1000.</param>
    /// <param name="cancellationToken">Cancels the statements.</param>
    /// <returns>The number of rows deleted in the transaction, without the receipts that were
    /// passed.</returns>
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

        // With the DDL's indexes, retention waits for no lock on a row or an index entry, so it is
        // never one side of a deadlock over them. The delete locks each receipt's entry in
        // ix_processed, its row and its primary key entry. An operation that holds one of the three
        // can want another, so the read takes all three first, READPAST, and passes a receipt when
        // one of them is held; the subquery is there for the primary key entry. The locks are
        // exclusive because an update lock admits a reader, for which the delete would wait.
        //
        // Only the batch may be locked. ix_processed is named because the primary key starts with
        // the same two keys and holds the pending deliveries too. The subquery finds one primary
        // key entry by all three keys. Of the DDL's indexes only the primary key serves that seek,
        // so it needs no name. Its TOP changes no result. Without it SQL Server can make the
        // subquery a join, which reads and locks the entries of the whole lane; it drops a constant
        // one.
        await using var command = SqlServerSql.Command(
            transaction,
            $"""
            WITH candidates AS (
                SELECT TOP (@batch) * FROM {quoted} AS finished
                    WITH (XLOCK, READPAST, ROWLOCK, FORCESEEK(ix_processed(subscription_key, producer_key, processed_at)))
                WHERE subscription_key = @subscription AND producer_key = @producer
                    AND processed_at < @cutoff AND dead_lettered_at IS NULL
                    AND EXISTS (
                        SELECT TOP (@batch) 1 FROM {quoted} AS entry WITH (XLOCK, READPAST, ROWLOCK, FORCESEEK)
                        WHERE entry.subscription_key = @subscription AND entry.producer_key = @producer
                            AND entry.message_id = finished.message_id
                    )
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
