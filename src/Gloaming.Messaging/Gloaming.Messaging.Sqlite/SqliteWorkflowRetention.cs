using System.Data.Common;
using Gloaming.AdoNet.StorageAuthoring;

namespace Gloaming.Messaging.Sqlite;

/// <summary>Deletes completed workflows from a SQLite table, only when the consumer calls
/// it.</summary>
/// <remarks>Authorize each call in consumer code.</remarks>
public static class SqliteWorkflowRetention
{
    /// <summary>Deletes at most one bounded batch of completed workflows of an exact type, on the
    /// caller's transaction.</summary>
    /// <remarks>
    /// A cutoff in the future makes every completed workflow of the type eligible. The cutoff
    /// compares at whole milliseconds, rounded down. A workflow that
    /// waits for a reply or for input is kept however old it is, and so is one without a completion
    /// time. After deletion a reply or signal finds no workflow, and a start with the same key runs the
    /// workflow again, with new requests. The delete takes the database write lock; the
    /// caller commits, and deletion takes effect then.
    /// </remarks>
    /// <param name="transaction">The caller's open transaction.</param>
    /// <param name="table">The workflow table.</param>
    /// <param name="workflowType">The exact workflow type, as its definition names it, for every
    /// tenant and every definition version.</param>
    /// <param name="completedBefore">Deletes workflows completed before this instant.</param>
    /// <param name="batchSize">The most rows to delete, from 1 through 1000.</param>
    /// <param name="cancellationToken">Cancels the statements.</param>
    /// <returns>The number of rows deleted in the transaction.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The batch size is out of range.</exception>
    /// <exception cref="ArgumentException">The type is one that
    /// <see cref="MessagingStorageRules.AdmitKey"/> refuses.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed; the driver's exception, if it threw one, is the inner exception. SQLite doesn't
    /// interrupt a wait for a lock: there this exception comes only when the lock is released or
    /// the command timeout passes, and the call has then written nothing. A call that gets the lock
    /// can also complete normally.</exception>
    /// <exception cref="InvalidOperationException">The transaction has ended, or an ambient
    /// transaction is current.</exception>
    public static async Task<int> DeleteCompletedBatchAsync(
        DbTransaction transaction,
        StorageTable table,
        string workflowType,
        DateTimeOffset completedBefore,
        int batchSize,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        MessagingStorageRules.AdmitKey(workflowType, nameof(workflowType));
        MessagingStorageRules.AdmitRetentionBatchSize(batchSize);

        string quoted = SqliteSql.Quote(table);
        DriverTransaction.RequireOpen(transaction, "Workflow retention");

        await using var command = SqliteSql.Command(
            transaction,
            $"""
            DELETE FROM {quoted}
            WHERE rowid IN (
                SELECT rowid FROM {quoted}
                WHERE workflow_type = @type AND status = 2 AND completed_at < @cutoff
                ORDER BY completed_at, id LIMIT @batch
            )
            """
        );
        SqliteSql.Parameter(command, "type", workflowType);
        SqliteSql.Parameter(command, "cutoff", completedBefore);
        SqliteSql.Parameter(command, "batch", batchSize);
        return await DatabaseCancellation.ExecuteNonQueryAsync(command, cancellationToken);
    }
}
