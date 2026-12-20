using System.Data.Common;

namespace Gloaming.Messaging.Sqlite;

/// <summary>Explicitly authorized SQLite maintenance for retained completed outbox work.</summary>
public static class SqliteOutboxRetention
{
    /// <summary>Deletes at most one bounded batch of completed work in an exact route, on the caller's
    /// transaction.</summary>
    /// <remarks>
    /// The cutoff must not be in the database's future, and compares at whole milliseconds, rounded
    /// down. Pending, leased and dead-lettered work is kept. The delete takes the database write lock;
    /// the caller commits, and deletion takes effect then. Repetition can remove another batch and is
    /// consumer policy.
    /// </remarks>
    /// <param name="transaction">The caller's open transaction.</param>
    /// <param name="table">The outbox table.</param>
    /// <param name="routeKey">The exact route whose completed work is deleted.</param>
    /// <param name="completedBefore">Deletes work completed before this instant.</param>
    /// <param name="batchSize">The most rows to delete, from 1 through 1000.</param>
    /// <param name="cancellationToken">Cancels the statements.</param>
    /// <returns>The number of rows deleted in the transaction.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The batch size is out of range, or the cutoff is in
    /// the database's future.</exception>
    /// <exception cref="ArgumentException">A key is one that
    /// <see cref="MessagingStorageRules.AdmitKey"/> refuses.</exception>
    /// <exception cref="InvalidOperationException">An ambient transaction exists.</exception>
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
        ArgumentNullException.ThrowIfNull(table);
        MessagingStorageRules.AdmitKey(routeKey, nameof(routeKey));
        MessagingStorageRules.AdmitRetentionBatchSize(batchSize);

        string quoted = SqliteSql.Quote(table);
        cancellationToken.ThrowIfCancellationRequested();
        SqliteSql.RequireTransaction(transaction, "Outbox retention");
        await SqliteMaintenance.RequirePastAsync(
            transaction,
            completedBefore,
            nameof(completedBefore),
            cancellationToken
        );

        await using var command = SqliteSql.Command(
            transaction,
            $"""
            DELETE FROM {quoted}
            WHERE rowid IN (
                SELECT rowid FROM {quoted}
                WHERE route_key = @route AND dispatched_at < @cutoff
                    AND dead_lettered_at IS NULL AND lease_token IS NULL AND lease_until IS NULL
                ORDER BY dispatched_at, message_id LIMIT @batch
            )
            """
        );
        SqliteSql.Parameter(command, "route", routeKey);
        SqliteSql.Parameter(command, "cutoff", completedBefore);
        SqliteSql.Parameter(command, "batch", batchSize);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

// Retention's cutoff rule, shared by the inbox and outbox. The clock read touches no table, so
// the delete that follows is the transaction's first access to the database.
internal static class SqliteMaintenance
{
    internal static async Task RequirePastAsync(
        DbTransaction transaction,
        DateTimeOffset cutoff,
        string paramName,
        CancellationToken cancellationToken
    )
    {
        await using var clock = SqliteSql.Command(transaction, $"SELECT {SqliteSql.Now}");
        long now = (long)(await clock.ExecuteScalarAsync(cancellationToken))!;
        if (cutoff.ToUnixTimeMilliseconds() > now)
            throw new ArgumentOutOfRangeException(
                paramName,
                "The cutoff must not be in the database's future."
            );
    }
}
