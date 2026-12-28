using System.Data.Common;

namespace Gloaming.Messaging.Postgres;

/// <summary>Deletes old processed deliveries from a PostgreSQL inbox table, only when the consumer
/// calls it.</summary>
/// <remarks>A deleted delivery is no longer recognized as a duplicate.</remarks>
public static class PostgresInboxRetention
{
    /// <summary>Deletes one bounded batch of processed receipts in an exact subscription and producer
    /// lane, on the caller's transaction.</summary>
    /// <remarks>
    /// A cutoff in the future makes every processed receipt of the lane eligible. Pending and
    /// dead-lettered work is kept. After deletion an old delivery can queue and execute again.
    /// The caller commits; deletion takes effect then. PostgreSQL grants and row-level security
    /// apply, not EF query filters. PostgreSQL lets a login lock a row only when it may update one,
    /// so the login needs <c>UPDATE</c> on at least one column beside <c>SELECT</c> and
    /// <c>DELETE</c>, and under row-level security a policy for <c>UPDATE</c> that admits the rows
    /// to delete.
    /// <para>
    /// A batch takes the oldest eligible receipts first and skips any it cannot lock immediately.
    /// A result smaller than <paramref name="batchSize"/>, even zero, can leave eligible receipts
    /// behind. Commit each batch and repeat while the batch is full. After a short batch, try again
    /// on the next scheduled run. The call can still wait for a table lock.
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
    /// <exception cref="ArgumentOutOfRangeException">The batch size is out of range.</exception>
    /// <exception cref="ArgumentException">A name in <paramref name="table"/> is longer than 63
    /// UTF-8 bytes, or a key is one that <see cref="MessagingStorageRules.AdmitKey"/>
    /// refuses.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed.</exception>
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

        string quoted = PostgresSql.Quote(table);
        PostgresSql.RequireTransaction(transaction, "Inbox retention", readCommitted: true);
        processedBefore = processedBefore.ToUniversalTime();

        // Retention waits for no row, so it is never one side of a deadlock over them. PostgreSQL's
        // plan decides in which order a delete locks its rows, and it can differ with the batch size
        // and the cutoff, so two deletes of one lane could each hold a receipt that the other wants.
        // So the read locks the batch, SKIP LOCKED, before the delete, which then meets only rows
        // that it holds.
        //
        // The delete matches the selected keys without repeating the condition, because the rows
        // are locked.
        await using var command = PostgresSql.Command(
            transaction,
            $"""
            WITH candidates AS MATERIALIZED (
                SELECT message_id FROM {quoted}
                WHERE subscription_key = @subscription AND producer_key = @producer
                    AND processed_at < @cutoff AND dead_lettered_at IS NULL
                ORDER BY processed_at, message_id LIMIT @batch
                FOR UPDATE SKIP LOCKED
            )
            DELETE FROM {quoted} AS incoming USING candidates
            WHERE incoming.subscription_key = @subscription AND incoming.producer_key = @producer
                AND incoming.message_id = candidates.message_id
            """
        );
        PostgresSql.Parameter(command, "subscription", subscriptionKey);
        PostgresSql.Parameter(command, "producer", producerKey);
        PostgresSql.Parameter(command, "cutoff", processedBefore);
        PostgresSql.Parameter(command, "batch", batchSize);
        return await DriverCallCancellation.RunAsync(
            command.ExecuteNonQueryAsync,
            cancellationToken
        );
    }
}
