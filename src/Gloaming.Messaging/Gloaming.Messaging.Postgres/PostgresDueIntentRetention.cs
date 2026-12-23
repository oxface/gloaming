using System.Data.Common;

namespace Gloaming.Messaging.Postgres;

/// <summary>Explicit PostgreSQL maintenance that deletes released and cancelled due intents.</summary>
public static class PostgresDueIntentRetention
{
    /// <summary>Deletes at most one bounded batch of released and cancelled occurrences in an exact
    /// scope, on the caller's transaction.</summary>
    /// <remarks>
    /// The cutoff compares the database time at which the occurrence was released or cancelled, not its
    /// due instant, and must not be in the database's future. Pending occurrences are kept however old
    /// they are. After deletion the occurrence key and delivery identity can be staged again, and
    /// suppression reports the occurrence missing. The caller commits; deletion takes effect then.
    /// PostgreSQL grants and row-level security apply, not EF query filters. Concurrent calls can wait
    /// and return fewer rows; zero is not an exhaustion guarantee.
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
    /// <exception cref="ArgumentOutOfRangeException">The batch size is out of range, or the cutoff is in
    /// the database's future.</exception>
    /// <exception cref="ArgumentException">The scope is one that
    /// <see cref="MessagingStorageRules.AdmitKey"/> refuses.</exception>
    /// <exception cref="InvalidOperationException">The transaction is not ReadCommitted, or an ambient
    /// transaction exists.</exception>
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
        ArgumentNullException.ThrowIfNull(table);
        MessagingStorageRules.AdmitKey(scopeKey, nameof(scopeKey));
        MessagingStorageRules.AdmitRetentionBatchSize(batchSize);

        string quoted = PostgresSql.Quote(table);
        cancellationToken.ThrowIfCancellationRequested();
        PostgresSql.RequireTransaction(transaction, "Due-intent retention", readCommitted: true);
        closedBefore = closedBefore.ToUniversalTime();
        await PostgresMaintenance.RequirePastAsync(
            transaction,
            closedBefore,
            nameof(closedBefore),
            cancellationToken
        );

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
