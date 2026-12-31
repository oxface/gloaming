using System.Data.Common;
using Gloaming.AdoNet.StorageAuthoring;

namespace Gloaming.Messaging.Postgres;

/// <summary>Reads the backlog of a PostgreSQL outbox table, without any dispatch or dead-letter
/// registration.</summary>
public static class PostgresOutboxDiagnostics
{
    /// <summary>Reads one exact route's counts and oldest eligible age at a single database statement
    /// time, on the caller's transaction.</summary>
    /// <remarks>
    /// Reads rows visible to the statement, including the caller's own uncommitted changes.
    /// For committed-only monitoring, use a separate ReadCommitted transaction with no pending writes.
    /// PostgreSQL grants and row-level security apply; EF query filters do not.
    /// </remarks>
    /// <param name="transaction">The caller's open ReadCommitted transaction.</param>
    /// <param name="table">The outbox table.</param>
    /// <param name="routeKey">The exact route.</param>
    /// <param name="cancellationToken">Cancels the statement.</param>
    /// <returns>The route's backlog at the statement's database time.</returns>
    /// <exception cref="ArgumentException">A name in <paramref name="table"/> is longer than 63
    /// UTF-8 bytes, or a key is one that <see cref="MessagingStorageRules.AdmitKey"/>
    /// refuses.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed.</exception>
    /// <exception cref="InvalidOperationException">The transaction has ended or is not
    /// ReadCommitted, or an ambient transaction is current.</exception>
    public static async Task<OutboxBacklogSnapshot> ReadBacklogAsync(
        DbTransaction transaction,
        StorageTable table,
        string routeKey,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        MessagingStorageRules.AdmitKey(routeKey, nameof(routeKey));

        string quoted = PostgresSql.Quote(table);
        DriverTransaction.RequireReadCommitted(transaction, "Outbox diagnostics");

        // Each subquery repeats one partial index's predicate, so the planner can use the pending and
        // dead-letter indexes and pass over the dispatched rows that retention keeps. With many counted
        // rows it can still choose a scan of the table.
        await using var command = PostgresSql.Command(
            transaction,
            $"""
            WITH observed AS MATERIALIZED (SELECT statement_timestamp() AS at)
            SELECT observed.at, pending.pending, pending.eligible, pending.delayed, pending.leased,
                stopped.dead_letters, pending.oldest_eligible
            FROM observed
            CROSS JOIN LATERAL (
                SELECT
                    count(*) AS pending,
                    count(*) FILTER (WHERE available_at <= observed.at
                        AND (lease_until IS NULL OR lease_until <= observed.at)) AS eligible,
                    count(*) FILTER (WHERE available_at > observed.at
                        AND (lease_until IS NULL OR lease_until <= observed.at)) AS delayed,
                    count(*) FILTER (WHERE lease_until > observed.at) AS leased,
                    min(queued_at) FILTER (WHERE available_at <= observed.at
                        AND (lease_until IS NULL OR lease_until <= observed.at)) AS oldest_eligible
                FROM {quoted}
                WHERE route_key = @route AND dispatched_at IS NULL AND dead_lettered_at IS NULL
            ) pending
            CROSS JOIN LATERAL (
                SELECT count(*) AS dead_letters
                FROM {quoted}
                WHERE route_key = @route AND dispatched_at IS NULL AND dead_lettered_at IS NOT NULL
            ) stopped
            """
        );
        PostgresSql.Parameter(command, "route", routeKey);
        var rows = await DriverRows.ReadAsync(command, Backlog, cancellationToken);
        return rows[0];
    }

    private static OutboxBacklogSnapshot Backlog(DbDataReader reader)
    {
        var observed = reader.GetFieldValue<DateTimeOffset>(0);
        TimeSpan? age = reader.IsDBNull(6)
            ? null
            : observed - reader.GetFieldValue<DateTimeOffset>(6);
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
