using System.Data.Common;

namespace Gloaming.Messaging.SqlServer;

/// <summary>Explicitly authorized SQL Server maintenance for retained completed outbox work.</summary>
public static class SqlServerOutboxRetention
{
    /// <summary>Deletes at most one bounded batch of completed work in an exact route, on the caller's
    /// transaction.</summary>
    /// <remarks>
    /// The cutoff must not be in the database's future. Pending, leased and dead-lettered work is kept.
    /// The caller commits; deletion takes effect then. SQL Server permissions apply, not EF
    /// query filters. Concurrent cleaners can wait and return fewer rows; zero is not an
    /// exhaustion guarantee. Repetition can remove another batch and is consumer policy.
    /// </remarks>
    /// <param name="transaction">The caller's open ReadCommitted transaction.</param>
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
    /// <exception cref="InvalidOperationException">The transaction is not ReadCommitted, or an ambient
    /// transaction exists.</exception>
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

        string quoted = SqlServerSql.Quote(table);
        cancellationToken.ThrowIfCancellationRequested();
        SqlServerSql.RequireTransaction(transaction, "Outbox retention", readCommitted: true);
        completedBefore = completedBefore.ToUniversalTime();
        await SqlServerMaintenance.RequirePastAsync(
            transaction,
            completedBefore,
            nameof(completedBefore),
            cancellationToken
        );

        await using var command = SqlServerSql.Command(
            transaction,
            $"""
            WITH candidates AS (
                SELECT TOP (@batch) * FROM {quoted}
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

// Retention's cutoff rule, shared by the inbox and outbox.
internal static class SqlServerMaintenance
{
    internal static async Task RequirePastAsync(
        DbTransaction transaction,
        DateTimeOffset cutoff,
        string paramName,
        CancellationToken cancellationToken
    )
    {
        await using var clock = SqlServerSql.Command(transaction, $"SELECT {SqlServerSql.Now}");
        var now = (DateTimeOffset)(await clock.ExecuteScalarAsync(cancellationToken))!;
        if (cutoff > now)
            throw new ArgumentOutOfRangeException(
                paramName,
                "The cutoff must not be in the database's future."
            );
    }
}
