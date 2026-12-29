using System.Data.Common;

namespace Gloaming.Messaging.Postgres;

/// <summary>Deletes released and suppressed due intents from a PostgreSQL table, only when the
/// consumer calls it.</summary>
public static class PostgresDueIntentRetention
{
    /// <summary>Deletes at most one bounded batch of released and suppressed occurrences in an
    /// exact scope, on the caller's transaction.</summary>
    /// <remarks>
    /// A cutoff in the future makes every released and suppressed occurrence of the scope
    /// eligible. The cutoff compares the database time at which the occurrence was released or
    /// suppressed, not its due instant. Pending occurrences are kept however old they are. After
    /// deletion the occurrence key and delivery identity can be staged again, and suppression
    /// reports the occurrence missing. The caller commits; deletion takes effect then. PostgreSQL
    /// grants and row-level security apply, not EF query filters. PostgreSQL lets a login lock a row
    /// only when it may update one, so the login needs <c>UPDATE</c> on at least one column beside
    /// <c>SELECT</c> and <c>DELETE</c>, and under row-level security a policy for <c>UPDATE</c> that
    /// admits the rows to delete.
    /// <para>
    /// A batch takes the eligible occurrences that closed first and skips any it cannot lock
    /// immediately. A result smaller than <paramref name="batchSize"/>, even zero, can leave eligible
    /// occurrences behind. Commit each batch and repeat while the batch is full. After a short batch,
    /// try again on the next scheduled run. The call can still wait for a table lock.
    /// </para>
    /// </remarks>
    /// <param name="transaction">The caller's open ReadCommitted transaction.</param>
    /// <param name="table">The due-intent table.</param>
    /// <param name="scopeKey">The exact scope whose released and suppressed occurrences are
    /// deleted.</param>
    /// <param name="closedBefore">Deletes occurrences released or suppressed before this
    /// instant.</param>
    /// <param name="batchSize">The most rows to delete, from 1 through 1000.</param>
    /// <param name="cancellationToken">Cancels the statements.</param>
    /// <returns>The number of rows deleted in the transaction, without the occurrences that were
    /// passed.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The batch size is out of range.</exception>
    /// <exception cref="ArgumentException">A name in <paramref name="table"/> is longer than 63
    /// UTF-8 bytes, or the scope is one that <see cref="MessagingStorageRules.AdmitKey"/>
    /// refuses.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed.</exception>
    /// <exception cref="InvalidOperationException">The transaction has ended or is not
    /// ReadCommitted, or an ambient transaction is current.</exception>
    public static async Task<int> DeleteClosedBatchAsync(
        DbTransaction transaction,
        StorageTable table,
        string scopeKey,
        DateTimeOffset closedBefore,
        int batchSize,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        MessagingStorageRules.AdmitKey(scopeKey, nameof(scopeKey));
        MessagingStorageRules.AdmitRetentionBatchSize(batchSize);

        string quoted = PostgresSql.Quote(table);
        PostgresSql.RequireTransaction(transaction, "Due-intent retention", readCommitted: true);
        closedBefore = closedBefore.ToUniversalTime();

        // Retention waits for no row, so it is never one side of a deadlock over them. PostgreSQL's
        // plan decides in which order a delete locks its rows, and it can differ with the batch size
        // and the cutoff, so two deletes of one scope could each hold an occurrence that the other
        // wants. So the read locks the batch, SKIP LOCKED, before the delete, which then meets only
        // rows that it holds.
        //
        // The delete matches the selected keys without repeating the condition, because the rows
        // are locked.
        await using var command = PostgresSql.Command(
            transaction,
            $"""
            WITH candidates AS MATERIALIZED (
                SELECT schedule_id, occurrence_id FROM {quoted}
                WHERE scope_key = @scope AND closed_at < @cutoff
                ORDER BY closed_at, schedule_id, occurrence_id LIMIT @batch
                FOR UPDATE SKIP LOCKED
            )
            DELETE FROM {quoted} AS intent USING candidates
            WHERE intent.scope_key = @scope AND intent.schedule_id = candidates.schedule_id
                AND intent.occurrence_id = candidates.occurrence_id
            """
        );
        PostgresSql.Parameter(command, "scope", scopeKey);
        PostgresSql.Parameter(command, "cutoff", closedBefore);
        PostgresSql.Parameter(command, "batch", batchSize);
        return await DriverCallCancellation.RunAsync(
            command.ExecuteNonQueryAsync,
            cancellationToken
        );
    }
}
