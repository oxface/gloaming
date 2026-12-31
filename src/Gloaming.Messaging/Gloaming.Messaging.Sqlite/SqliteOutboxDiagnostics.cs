using System.Data.Common;
using Gloaming.AdoNet.StorageAuthoring;

namespace Gloaming.Messaging.Sqlite;

/// <summary>Reads the backlog of a SQLite outbox table, without any dispatch or dead-letter
/// registration.</summary>
public static class SqliteOutboxDiagnostics
{
    /// <summary>Reads one exact route's counts and oldest eligible age at a single database time, on the
    /// caller's transaction.</summary>
    /// <remarks>
    /// Reads the transaction's snapshot, including its own uncommitted changes; it takes no write lock.
    /// For committed-only monitoring, use a separate transaction with no pending writes.
    /// </remarks>
    /// <param name="transaction">The caller's open transaction.</param>
    /// <param name="table">The outbox table.</param>
    /// <param name="routeKey">The exact route.</param>
    /// <param name="cancellationToken">Cancels the statement.</param>
    /// <returns>The route's backlog at the statement's database time.</returns>
    /// <exception cref="ArgumentException">A key is one that
    /// <see cref="MessagingStorageRules.AdmitKey"/> refuses.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed.</exception>
    /// <exception cref="InvalidOperationException">The transaction has ended, or an ambient
    /// transaction is current.</exception>
    public static async Task<OutboxBacklogSnapshot> ReadBacklogAsync(
        DbTransaction transaction,
        StorageTable table,
        string routeKey,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        MessagingStorageRules.AdmitKey(routeKey, nameof(routeKey));

        string quoted = SqliteSql.Quote(table);
        DriverTransaction.RequireOpen(transaction, "Outbox diagnostics");

        // One aggregate row is computed in one statement step, so every 'now' below is one time.
        // Each subquery repeats one partial index's predicate, so the planner can use the pending and
        // dead-letter indexes and pass over the dispatched rows that retention keeps. With many counted
        // rows it can still choose a scan of the table.
        await using var command = SqliteSql.Command(
            transaction,
            $"""
            SELECT {SqliteSql.Now} AS observed,
                pending.total, pending.eligible, pending.delayed, pending.leased,
                (
                    SELECT count(*)
                    FROM {quoted}
                    WHERE route_key = @route AND dispatched_at IS NULL AND dead_lettered_at IS NOT NULL
                ),
                pending.oldest_eligible
            FROM (
                SELECT
                    count(*) AS total,
                    count(*) FILTER (WHERE available_at <= {SqliteSql.Now}
                        AND (lease_until IS NULL OR lease_until <= {SqliteSql.Now})) AS eligible,
                    count(*) FILTER (WHERE available_at > {SqliteSql.Now}
                        AND (lease_until IS NULL OR lease_until <= {SqliteSql.Now})) AS delayed,
                    count(*) FILTER (WHERE lease_until > {SqliteSql.Now}) AS leased,
                    min(queued_at) FILTER (WHERE available_at <= {SqliteSql.Now}
                        AND (lease_until IS NULL OR lease_until <= {SqliteSql.Now})) AS oldest_eligible
                FROM {quoted}
                WHERE route_key = @route AND dispatched_at IS NULL AND dead_lettered_at IS NULL
            ) AS pending
            """
        );
        SqliteSql.Parameter(command, "route", routeKey);
        await using var reader = await DatabaseCancellation.ExecuteReaderAsync(
            command,
            cancellationToken
        );
        await DatabaseCancellation.ReadAsync(reader, cancellationToken);
        var observed = SqliteSql.Time(reader, 0);
        TimeSpan? age = reader.IsDBNull(6) ? null : observed - SqliteSql.Time(reader, 6);
        return new(
            observed,
            reader.GetInt64(1),
            reader.GetInt64(2),
            reader.GetInt64(3),
            reader.GetInt64(4),
            reader.GetInt64(5),
            age
        );
    }
}
