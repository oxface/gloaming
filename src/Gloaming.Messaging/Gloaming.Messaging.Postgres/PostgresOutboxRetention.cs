using System.Data.Common;

namespace Gloaming.Messaging.Postgres;

/// <summary>Deletes completed work from a PostgreSQL outbox table, only when the consumer calls
/// it.</summary>
/// <remarks>Authorize each call in consumer code.</remarks>
public static class PostgresOutboxRetention
{
    /// <summary>Deletes at most one bounded batch of completed work in an exact route, on the caller's
    /// transaction.</summary>
    /// <remarks>
    /// A cutoff in the future is not refused: it deletes every completed row of the route,
    /// batch by batch. Pending, leased and dead-lettered work is kept. The caller commits;
    /// deletion takes effect then. PostgreSQL grants and row-level security apply, not EF query
    /// filters. PostgreSQL lets a login lock a row only when it may update one, so the login needs
    /// <c>UPDATE</c> on at least one column beside <c>SELECT</c> and <c>DELETE</c>, and under
    /// row-level security a policy for <c>UPDATE</c> that admits the rows to delete.
    /// <para>
    /// A batch takes the oldest eligible messages first and skips any it cannot lock immediately.
    /// A result smaller than <paramref name="batchSize"/>, even zero, can leave eligible messages
    /// behind. Commit each batch and repeat while the batch is full. After a short batch, try again
    /// on the next scheduled run. The call can still wait for a table lock.
    /// </para>
    /// </remarks>
    /// <param name="transaction">The caller's open ReadCommitted transaction.</param>
    /// <param name="table">The outbox table.</param>
    /// <param name="routeKey">The exact route whose completed work is deleted.</param>
    /// <param name="completedBefore">Deletes work completed before this instant.</param>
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
    public static async Task<int> DeleteCompletedBatchAsync(
        DbTransaction transaction,
        StorageTable table,
        string routeKey,
        DateTimeOffset completedBefore,
        int batchSize,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        MessagingStorageRules.AdmitKey(routeKey, nameof(routeKey));
        MessagingStorageRules.AdmitRetentionBatchSize(batchSize);

        string quoted = PostgresSql.Quote(table);
        PostgresSql.RequireTransaction(transaction, "Outbox retention", readCommitted: true);
        completedBefore = completedBefore.ToUniversalTime();

        // Retention waits for no row, so it is never one side of a deadlock over them. The
        // completion of a batch keeps the lock of a message that a successor dispatched while it
        // waited, and can want the next one. So the read locks the batch, SKIP LOCKED, before the
        // delete, which then meets only rows that it holds. An order of the locks would do instead
        // only while every statement that locks several messages kept to the same one, and
        // retention would still wait.
        //
        // The delete matches the selected keys without repeating the condition, because the rows
        // are locked.
        await using var command = PostgresSql.Command(
            transaction,
            $"""
            WITH candidates AS MATERIALIZED (
                SELECT message_id FROM {quoted}
                WHERE route_key = @route AND dispatched_at < @cutoff
                    AND dead_lettered_at IS NULL AND lease_token IS NULL AND lease_until IS NULL
                ORDER BY dispatched_at, message_id LIMIT @batch
                FOR UPDATE SKIP LOCKED
            )
            DELETE FROM {quoted} AS outgoing USING candidates
            WHERE outgoing.message_id = candidates.message_id
            """
        );
        PostgresSql.Parameter(command, "route", routeKey);
        PostgresSql.Parameter(command, "cutoff", completedBefore);
        PostgresSql.Parameter(command, "batch", batchSize);
        return await DriverCallCancellation.RunAsync(
            command.ExecuteNonQueryAsync,
            cancellationToken
        );
    }
}
