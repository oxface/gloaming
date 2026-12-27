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
    /// A cutoff in the future is not refused: it deletes every processed receipt of the lane,
    /// batch by batch, and a redelivered message then runs its handler again. Pending and
    /// dead-lettered work is kept. After deletion an old delivery can queue and execute again.
    /// The caller commits; deletion takes effect then. PostgreSQL grants and row-level security
    /// apply, not EF query filters. Concurrent calls can wait and return fewer rows; zero is
    /// not an exhaustion guarantee. They can also deadlock, for example when their batch sizes or
    /// cutoffs differ, and PostgreSQL then fails one of them.
    /// </remarks>
    /// <param name="transaction">The caller's open ReadCommitted transaction.</param>
    /// <param name="table">The inbox table.</param>
    /// <param name="subscriptionKey">The exact subscription.</param>
    /// <param name="producerKey">The exact producer.</param>
    /// <param name="processedBefore">Deletes receipts processed before this instant.</param>
    /// <param name="batchSize">The most rows to delete, from 1 through 1000.</param>
    /// <param name="cancellationToken">Cancels the statements.</param>
    /// <returns>The number of rows deleted in the transaction.</returns>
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

        // Gloaming never changes a processed delivery, so the delete matches the selected keys without
        // repeating the condition.
        await using var command = PostgresSql.Command(
            transaction,
            $"""
            WITH candidates AS MATERIALIZED (
                SELECT message_id FROM {quoted}
                WHERE subscription_key = @subscription AND producer_key = @producer
                    AND processed_at < @cutoff AND dead_lettered_at IS NULL
                ORDER BY processed_at, message_id LIMIT @batch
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
