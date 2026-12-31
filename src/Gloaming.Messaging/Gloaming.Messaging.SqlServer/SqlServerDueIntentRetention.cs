using System.Data.Common;
using Gloaming.AdoNet.StorageAuthoring;

namespace Gloaming.Messaging.SqlServer;

/// <summary>Deletes released and suppressed due intents from a SQL Server table, only when the
/// consumer calls it.</summary>
public static class SqlServerDueIntentRetention
{
    /// <summary>Deletes at most one bounded batch of released and suppressed occurrences in an
    /// exact scope, on the caller's transaction.</summary>
    /// <remarks>
    /// A cutoff in the future makes every released and suppressed occurrence of the scope
    /// eligible. The cutoff compares the database time at which the occurrence was released or
    /// suppressed, not its due instant. Pending occurrences are kept however old they are. After
    /// deletion the occurrence key and delivery identity can be staged again, and suppression
    /// reports the occurrence missing. The caller commits; deletion takes effect then. SQL Server
    /// permissions apply, not EF query filters.
    /// <para>
    /// A batch takes the eligible occurrences that closed first and skips any it cannot lock
    /// immediately. A result smaller than <paramref name="batchSize"/>, even zero, can leave eligible
    /// occurrences behind. Commit each batch and repeat while the batch is full. After a short batch,
    /// try again on the next scheduled run. The call can still wait for a page or table lock, or for
    /// an occurrence's entry in an index that you added.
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
    /// <exception cref="ArgumentException">A name in <paramref name="table"/> is longer than 128
    /// UTF-16 code units, or the scope is one that <see cref="MessagingStorageRules.AdmitKey"/>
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

        string quoted = SqlServerSql.Quote(table);
        DriverTransaction.RequireReadCommitted(transaction, "Due-intent retention");

        closedBefore = closedBefore.ToUniversalTime();

        // As for the inbox (SqlServerInboxRetention): with the DDL's indexes, retention waits for no
        // lock on a row or an index entry. The delete locks each occurrence's entry in ix_closed, its
        // row and its entry in the unique index on message_id, so the read takes all three first,
        // READPAST, and passes an occurrence when one of them is held; the subquery is there for the
        // last one. Its TOP keeps SQL Server from making it a join that locks other entries.
        //
        // ix_closed is named because the primary key starts with the scope too and holds the pending
        // occurrences.
        await using var command = SqlServerSql.Command(
            transaction,
            $"""
            WITH candidates AS (
                SELECT TOP (@batch) * FROM {quoted} AS closed
                    WITH (XLOCK, READPAST, ROWLOCK, FORCESEEK(ix_closed(scope_key, closed_at)))
                WHERE scope_key = @scope AND closed_at < @cutoff
                    AND EXISTS (
                        SELECT TOP (@batch) 1 FROM {quoted} AS entry WITH (XLOCK, READPAST, ROWLOCK, FORCESEEK)
                        WHERE entry.message_id = closed.message_id
                    )
                ORDER BY closed_at, schedule_id, occurrence_id
            )
            DELETE FROM candidates
            """
        );
        SqlServerSql.Parameter(command, "scope", scopeKey);
        SqlServerSql.Parameter(command, "cutoff", closedBefore);
        SqlServerSql.Parameter(command, "batch", batchSize);
        return await SqlServerSql.ExecuteCountAsync(command, cancellationToken);
    }
}
