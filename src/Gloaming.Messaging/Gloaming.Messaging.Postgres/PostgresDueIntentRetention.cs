using System.Data.Common;

namespace Gloaming.Messaging.Postgres;

/// <summary>Deletes released and cancelled due intents from a PostgreSQL table, only when the
/// consumer calls it.</summary>
public static class PostgresDueIntentRetention
{
    /// <summary>Deletes at most one bounded batch of released and cancelled occurrences in an exact
    /// scope, on the caller's transaction.</summary>
    /// <remarks>
    /// A cutoff in the future is not refused: it deletes every released and cancelled
    /// occurrence of the scope, batch by batch. The cutoff compares the database time at which
    /// the occurrence was released or cancelled, not its due instant. Pending occurrences are
    /// kept however old they are. After deletion the occurrence key and delivery identity can
    /// be staged again, and suppression reports the occurrence missing. The caller commits;
    /// deletion takes effect then. PostgreSQL grants and row-level security apply, not EF query
    /// filters. Concurrent calls can wait and return fewer rows; zero is not an exhaustion
    /// guarantee. They can also deadlock, for example when their batch sizes or cutoffs differ, and
    /// PostgreSQL then fails one of them.
    /// </remarks>
    /// <param name="transaction">The caller's open ReadCommitted transaction.</param>
    /// <param name="table">The due-intent table.</param>
    /// <param name="scopeKey">The exact scope whose released and cancelled occurrences are
    /// deleted.</param>
    /// <param name="closedBefore">Deletes occurrences released or cancelled before this
    /// instant.</param>
    /// <param name="batchSize">The most rows to delete, from 1 through 1000.</param>
    /// <param name="cancellationToken">Cancels the statements.</param>
    /// <returns>The number of rows deleted in the transaction.</returns>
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

        // Only a released or cancelled occurrence has a closing time (ck_due_intent_closed). No
        // operation reopens one or changes that time, so the delete matches the selected keys without
        // repeating the condition.
        await using var command = PostgresSql.Command(
            transaction,
            $"""
            WITH candidates AS MATERIALIZED (
                SELECT schedule_id, occurrence_id FROM {quoted}
                WHERE scope_key = @scope AND closed_at < @cutoff
                ORDER BY closed_at, schedule_id, occurrence_id LIMIT @batch
            )
            DELETE FROM {quoted} AS intent USING candidates
            WHERE intent.scope_key = @scope AND intent.schedule_id = candidates.schedule_id
                AND intent.occurrence_id = candidates.occurrence_id
            """
        );
        PostgresSql.Parameter(command, "scope", scopeKey);
        PostgresSql.Parameter(command, "cutoff", closedBefore);
        PostgresSql.Parameter(command, "batch", batchSize);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
