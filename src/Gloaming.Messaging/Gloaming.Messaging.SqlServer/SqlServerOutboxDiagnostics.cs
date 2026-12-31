using System.Data.Common;
using Gloaming.AdoNet.StorageAuthoring;

namespace Gloaming.Messaging.SqlServer;

/// <summary>Reads the backlog of a SQL Server outbox table, without any dispatch or dead-letter
/// registration.</summary>
public static class SqlServerOutboxDiagnostics
{
    /// <summary>Reads one exact route's counts and oldest eligible age at a single database clock
    /// time, on the caller's transaction.</summary>
    /// <remarks>
    /// Reads rows visible to the statement, including the caller's own uncommitted changes. With
    /// <c>READ_COMMITTED_SNAPSHOT</c> off, the read can wait for other transactions' uncommitted writes
    /// to the table. For committed-only monitoring, use a separate ReadCommitted transaction
    /// with no pending writes. SQL Server permissions apply; EF query filters do not.
    /// </remarks>
    /// <param name="transaction">The caller's open ReadCommitted transaction.</param>
    /// <param name="table">The outbox table.</param>
    /// <param name="routeKey">The exact route.</param>
    /// <param name="cancellationToken">Cancels the statement.</param>
    /// <returns>The route's backlog at the statement's database time.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed.</exception>
    /// <exception cref="ArgumentException">A name in <paramref name="table"/> is longer than 128
    /// UTF-16 code units, or a key is one that <see cref="MessagingStorageRules.AdmitKey"/>
    /// refuses.</exception>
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

        string quoted = SqlServerSql.Quote(table);
        DriverTransaction.RequireReadCommitted(transaction, "Outbox diagnostics");

        // Each subquery repeats one filtered index's predicate, so the planner can use the pending and
        // dead-letter indexes and pass over the dispatched rows that retention keeps. With many counted
        // rows it can still choose a scan of the table.
        await using var command = SqlServerSql.Command(
            transaction,
            $"""
            {SqlServerSql.DeclareNow}
            SELECT {SqlServerSql.Now}, pending.total, pending.eligible, pending.delayed, pending.leased,
                stopped.total, pending.oldest_eligible
            FROM (
                SELECT
                    COUNT_BIG(*) AS total,
                    COUNT_BIG(CASE WHEN available_at <= {SqlServerSql.Now}
                        AND (lease_until IS NULL OR lease_until <= {SqlServerSql.Now}) THEN 1 END) AS eligible,
                    COUNT_BIG(CASE WHEN available_at > {SqlServerSql.Now}
                        AND (lease_until IS NULL OR lease_until <= {SqlServerSql.Now}) THEN 1 END) AS delayed,
                    COUNT_BIG(CASE WHEN lease_until > {SqlServerSql.Now} THEN 1 END) AS leased,
                    MIN(CASE WHEN available_at <= {SqlServerSql.Now}
                        AND (lease_until IS NULL OR lease_until <= {SqlServerSql.Now}) THEN queued_at END) AS oldest_eligible
                FROM {quoted}
                WHERE route_key = @route AND dispatched_at IS NULL AND dead_lettered_at IS NULL
            ) AS pending
            CROSS JOIN (
                SELECT COUNT_BIG(*) AS total
                FROM {quoted}
                WHERE route_key = @route AND dispatched_at IS NULL AND dead_lettered_at IS NOT NULL
            ) AS stopped
            """
        );
        SqlServerSql.Parameter(command, "route", routeKey);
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
