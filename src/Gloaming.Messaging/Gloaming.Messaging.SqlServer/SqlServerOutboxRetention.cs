using System.Data.Common;
using Gloaming.AdoNet.StorageAuthoring;

namespace Gloaming.Messaging.SqlServer;

/// <summary>Deletes dispatched work from a SQL Server outbox table, only when the consumer calls
/// it.</summary>
/// <remarks>Authorize each call in consumer code.</remarks>
public static class SqlServerOutboxRetention
{
    /// <summary>Deletes at most one bounded batch of dispatched work in an exact route, on the
    /// caller's transaction.</summary>
    /// <remarks>
    /// A cutoff in the future is not refused: it deletes every dispatched row of the route,
    /// batch by batch. Pending, leased and dead-lettered work is kept. The caller commits;
    /// deletion takes effect then. SQL Server permissions apply, not EF query filters.
    /// <para>
    /// A batch takes the oldest eligible messages first and skips any it cannot lock immediately.
    /// A result smaller than <paramref name="batchSize"/>, even zero, can leave eligible messages
    /// behind. Commit each batch and repeat while the batch is full. After a short batch, try again
    /// on the next scheduled run. The call can still wait for a page or table lock, or for a
    /// message's entry in an index that you added.
    /// </para>
    /// </remarks>
    /// <param name="transaction">The caller's open ReadCommitted transaction.</param>
    /// <param name="table">The outbox table.</param>
    /// <param name="routeKey">The exact route whose dispatched work is deleted.</param>
    /// <param name="dispatchedBefore">Deletes work dispatched before this instant.</param>
    /// <param name="batchSize">The most rows to delete, from 1 through 1000.</param>
    /// <param name="cancellationToken">Cancels the statements.</param>
    /// <returns>The number of rows deleted in the transaction.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The batch size is out of range.</exception>
    /// <exception cref="ArgumentException">A name in <paramref name="table"/> is longer than 128
    /// UTF-16 code units, or a key is one that <see cref="MessagingStorageRules.AdmitKey"/>
    /// refuses.</exception>
    /// <exception cref="InvalidOperationException">The transaction has ended or is not
    /// ReadCommitted, or an ambient transaction is current.</exception>
    public static async Task<int> DeleteDispatchedBatchAsync(
        DbTransaction transaction,
        StorageTable table,
        string routeKey,
        DateTimeOffset dispatchedBefore,
        int batchSize,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        MessagingStorageRules.AdmitKey(routeKey, nameof(routeKey));
        MessagingStorageRules.AdmitRetentionBatchSize(batchSize);

        string quoted = SqlServerSql.Quote(table);
        DriverTransaction.RequireReadCommitted(transaction, "Outbox retention");

        dispatchedBefore = dispatchedBefore.ToUniversalTime();

        // With the DDL's indexes, retention waits for no lock on a row or an index entry, so it is
        // never one side of a deadlock over them. The delete locks each message's entry in the
        // index on dispatched messages and its row. The completion of a batch holds both for its
        // first messages and can want the row of a later one, which a successor dispatched. So the
        // read takes both first, READPAST, and passes a message when one of them is held: it finds
        // the entry, then the row by its key, for the conditions that the index doesn't hold. The
        // locks are exclusive because an update lock admits a reader, for which the delete would
        // wait.
        //
        // Only dispatched messages may be locked: the batch, and the entries that SQL Server reads
        // ahead of it, which another cleaner then passes. A scan of the clustered index, which SQL
        // Server prefers for a small table, would lock all that it reads. FORCESEEK leaves the
        // index on dispatched messages, which holds no enqueued one; ROWLOCK keeps the locks off
        // the pages that enqueues insert into.
        await using var command = SqlServerSql.Command(
            transaction,
            $"""
            WITH candidates AS (
                SELECT TOP (@batch) * FROM {quoted} WITH (XLOCK, READPAST, ROWLOCK, FORCESEEK)
                WHERE route_key = @route AND dispatched_at < @cutoff
                    AND dead_lettered_at IS NULL AND lease_token IS NULL AND lease_until IS NULL
                ORDER BY dispatched_at, message_id
            )
            DELETE FROM candidates
            """
        );
        SqlServerSql.Parameter(command, "route", routeKey);
        SqlServerSql.Parameter(command, "cutoff", dispatchedBefore);
        SqlServerSql.Parameter(command, "batch", batchSize);
        return await SqlServerSql.ExecuteCountAsync(command, cancellationToken);
    }
}
