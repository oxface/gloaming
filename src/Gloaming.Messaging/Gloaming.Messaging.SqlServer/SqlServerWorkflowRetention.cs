using System.Data.Common;
using Gloaming.AdoNet.StorageAuthoring;

namespace Gloaming.Messaging.SqlServer;

/// <summary>Deletes completed workflows from a SQL Server table, only when the consumer calls
/// it.</summary>
/// <remarks>Authorize each call in consumer code.</remarks>
public static class SqlServerWorkflowRetention
{
    // How many held workflows a batch can pass without getting smaller than it could be.
    private const int SpareRows = 1000;

    /// <summary>Deletes at most one bounded batch of completed workflows of an exact type, on the
    /// caller's transaction.</summary>
    /// <remarks>
    /// A cutoff in the future makes every completed workflow of the type eligible. A workflow that
    /// waits for a reply or for input is kept however old it is, and so is one without a completion
    /// time. After deletion a reply or signal finds no workflow, and a start with the same key runs the
    /// workflow again, with new requests. The caller commits; deletion takes effect then. SQL Server
    /// permissions apply, not EF query filters.
    /// <para>
    /// A batch takes the eligible workflows that completed first and skips any it cannot lock
    /// immediately. A result smaller than <paramref name="batchSize"/>, even zero, can leave eligible
    /// workflows behind. Commit each batch and repeat while the batch is full. After a short batch,
    /// try again on the next scheduled run. The call can still wait for a page or table lock, or for
    /// a workflow's entry in an index that you added.
    /// </para>
    /// </remarks>
    /// <param name="transaction">The caller's open ReadCommitted transaction.</param>
    /// <param name="table">The workflow table.</param>
    /// <param name="workflowType">The exact workflow type, as its definition names it, for every
    /// tenant and every definition version.</param>
    /// <param name="completedBefore">Deletes workflows completed before this instant.</param>
    /// <param name="batchSize">The most rows to delete, from 1 through 1000.</param>
    /// <param name="cancellationToken">Cancels the statements.</param>
    /// <returns>The number of rows deleted in the transaction, without the workflows that were
    /// passed.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The batch size is out of range.</exception>
    /// <exception cref="ArgumentException">A name in <paramref name="table"/> is longer than 128
    /// UTF-16 code units, or the type is one that <see cref="MessagingStorageRules.AdmitKey"/>
    /// refuses.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed.</exception>
    /// <exception cref="InvalidOperationException">The transaction has ended or is not
    /// ReadCommitted, or an ambient transaction is current.</exception>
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

        string quoted = SqlServerSql.Quote(table);
        DriverTransaction.RequireReadCommitted(transaction, "Workflow retention");

        completedBefore = completedBefore.ToUniversalTime();

        // Retention waits for no row, so it is never one side of a deadlock over them. No index of the
        // DDL has the completion time, so finding the oldest reads every workflow of the type. An
        // exclusive lock in that read would stay on each eligible row. So "oldest" reads with shared
        // locks that end with each row, and passes what others hold exclusively; READCOMMITTEDLOCK is
        // there because SQL Server refuses READPAST beside READ_COMMITTED_SNAPSHOT. "locked" takes
        // those rows in order, exclusively, until it has the batch. A turn's update lock admits the
        // first read and not the second, and the spare rows make up for the ones passed there.
        //
        // The loop joins keep the order in which the statement is written, so that the delete seeks
        // only rows that it holds.
        await using var command = SqlServerSql.Command(
            transaction,
            $"""
            WITH oldest AS (
                SELECT TOP (@batch + {SpareRows}) id, completed_at
                FROM {quoted} WITH (READCOMMITTEDLOCK, READPAST, ROWLOCK)
                WHERE workflow_type = @type AND status = 2 AND completed_at < @cutoff
                ORDER BY completed_at, id
            ), locked AS (
                SELECT TOP (@batch) entry.id
                FROM oldest INNER LOOP JOIN {quoted} AS entry WITH (XLOCK, READPAST, ROWLOCK, FORCESEEK)
                    ON entry.workflow_type = @type AND entry.id = oldest.id
                WHERE entry.status = 2 AND entry.completed_at < @cutoff
                ORDER BY oldest.completed_at, oldest.id
            )
            DELETE workflow
            FROM locked INNER LOOP JOIN {quoted} AS workflow WITH (ROWLOCK, FORCESEEK)
                ON workflow.workflow_type = @type AND workflow.id = locked.id
            """
        );
        SqlServerSql.Parameter(command, "type", workflowType);
        SqlServerSql.Parameter(command, "cutoff", completedBefore);
        SqlServerSql.Parameter(command, "batch", batchSize);
        return await SqlServerSql.ExecuteCountAsync(command, cancellationToken);
    }
}
