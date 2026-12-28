using System.Data.Common;

namespace Gloaming.Messaging.SqlServer;

/// <summary>Deletes completed work from a SQL Server outbox table, only when the consumer calls
/// it.</summary>
/// <remarks>Authorize each call in consumer code.</remarks>
public static class SqlServerOutboxRetention
{
    /// <summary>Deletes at most one bounded batch of completed work in an exact route, on the caller's
    /// transaction.</summary>
    /// <remarks>
    /// A cutoff in the future is not refused: it deletes every completed row of the route,
    /// batch by batch. Pending, leased and dead-lettered work is kept. The caller commits;
    /// deletion takes effect then. SQL Server permissions apply, not EF query filters.
    /// Concurrent cleaners can wait and return fewer rows; zero is not an exhaustion guarantee.
    /// Repetition can remove another batch and is consumer policy.
    /// </remarks>
    /// <param name="transaction">The caller's open ReadCommitted transaction.</param>
    /// <param name="table">The outbox table.</param>
    /// <param name="routeKey">The exact route whose completed work is deleted.</param>
    /// <param name="completedBefore">Deletes work completed before this instant.</param>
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

        string quoted = SqlServerSql.Quote(table);
        SqlServerSql.RequireTransaction(transaction, "Outbox retention", readCommitted: true);
        completedBefore = completedBefore.ToUniversalTime();

        // Only the rows to delete may be locked. A delete keeps update locks on what its scan reads, so
        // a scan of the clustered index, which SQL Server prefers for a small table, waits for every
        // open enqueue and, once it locks pages, deadlocks with one. FORCESEEK leaves the index on
        // dispatched messages, which holds no enqueued one; ROWLOCK keeps the locks off the pages that
        // enqueues insert into.
        await using var command = SqlServerSql.Command(
            transaction,
            $"""
            WITH candidates AS (
                SELECT TOP (@batch) * FROM {quoted} WITH (ROWLOCK, FORCESEEK)
                WHERE route_key = @route AND dispatched_at < @cutoff
                    AND dead_lettered_at IS NULL AND lease_token IS NULL AND lease_until IS NULL
                ORDER BY dispatched_at, message_id
            )
            DELETE FROM candidates
            """
        );
        SqlServerSql.Parameter(command, "route", routeKey);
        SqlServerSql.Parameter(command, "cutoff", completedBefore);
        SqlServerSql.Parameter(command, "batch", batchSize);
        return await SqlServerSql.ExecuteCountAsync(command, cancellationToken);
    }
}
