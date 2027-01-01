using System.Data.Common;
using Gloaming.AdoNet.StorageAuthoring;

namespace Gloaming.Messaging.Postgres;

/// <summary>Deletes completed workflows from a PostgreSQL table, only when the consumer calls
/// it.</summary>
/// <remarks>Authorize each call in consumer code.</remarks>
public static class PostgresWorkflowRetention
{
    /// <summary>Deletes at most one bounded batch of completed workflows of an exact type, on the
    /// caller's transaction.</summary>
    /// <remarks>
    /// A cutoff in the future makes every completed workflow of the type eligible. A workflow that
    /// waits for a reply or for input is kept however old it is, and so is one without a completion
    /// time. After deletion a reply or signal finds no workflow, and a start with the same key runs the
    /// workflow again, with new requests. The caller commits; deletion takes effect then. PostgreSQL
    /// grants and row-level security apply, not EF query filters. PostgreSQL lets a login lock a row
    /// only when it may update one, so the login needs <c>UPDATE</c> on at least one column beside
    /// <c>SELECT</c> and <c>DELETE</c>, and under row-level security a policy for <c>UPDATE</c> that
    /// admits the rows to delete.
    /// <para>
    /// A batch takes the eligible workflows that completed first and skips any it cannot lock
    /// immediately. A result smaller than <paramref name="batchSize"/>, even zero, can leave eligible
    /// workflows behind. Commit each batch and repeat while the batch is full. After a short batch,
    /// try again on the next scheduled run. The call can still wait for a table lock.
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
    /// <exception cref="ArgumentException">A name in <paramref name="table"/> is longer than 63
    /// UTF-8 bytes, or the type is one that <see cref="MessagingStorageRules.AdmitKey"/>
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

        string quoted = PostgresSql.Quote(table);
        DriverTransaction.RequireReadCommitted(transaction, "Workflow retention");

        completedBefore = completedBefore.ToUniversalTime();

        // Retention waits for no row, so it is never one side of a deadlock over them. The read locks
        // the batch, SKIP LOCKED, before the delete, which then meets only rows that it holds. The
        // delete matches the selected IDs without repeating the condition, because the rows are locked.
        await using var command = PostgresSql.Command(
            transaction,
            $"""
            WITH candidates AS MATERIALIZED (
                SELECT id FROM {quoted}
                WHERE workflow_type = @type AND status = 2 AND completed_at < @cutoff
                ORDER BY completed_at, id LIMIT @batch
                FOR UPDATE SKIP LOCKED
            )
            DELETE FROM {quoted} AS workflow USING candidates
            WHERE workflow.workflow_type = @type AND workflow.id = candidates.id
            """
        );
        PostgresSql.Parameter(command, "type", workflowType);
        PostgresSql.Parameter(command, "cutoff", completedBefore);
        PostgresSql.Parameter(command, "batch", batchSize);
        return await DriverCallCancellation.ExecuteNonQueryAsync(command, cancellationToken);
    }
}
