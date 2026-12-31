using System.Data.Common;
using Gloaming.AdoNet.StorageAuthoring;

namespace Gloaming.Messaging.SqlServer;

/// <summary>Reads the backlog of a SQL Server inbox table, without any registration.</summary>
public static class SqlServerInboxDiagnostics
{
    /// <summary>Reads every subscription's counts and oldest waiting age at a single database clock
    /// time, on the caller's transaction.</summary>
    /// <remarks>
    /// Reads rows visible to the statement, including the caller's own uncommitted changes. With
    /// <c>READ_COMMITTED_SNAPSHOT</c> off, the read can wait for other transactions' uncommitted writes
    /// to the table. For committed-only monitoring, use a separate ReadCommitted transaction
    /// with no pending writes. SQL Server permissions apply; EF query filters do not.
    /// With <c>READ_COMMITTED_SNAPSHOT</c> off, the read also locks as it goes and can mix states: a
    /// delivery that a retry, a dead letter or a redrive moves meanwhile can be counted twice or not at
    /// all. With it on, the counts are of one snapshot plus the caller's own writes.
    /// Counts the waiting and dead-lettered deliveries of the whole table. The filtered indexes on them let
    /// the database pass over the processed ones while the counted ones are few; with another
    /// distribution or plan it can read the whole table.
    /// </remarks>
    /// <param name="transaction">The caller's open ReadCommitted transaction.</param>
    /// <param name="table">The inbox table.</param>
    /// <param name="cancellationToken">Cancels the statement.</param>
    /// <returns>The backlog of each subscription that has any, at the statement's database
    /// time.</returns>
    /// <exception cref="ArgumentException">A name in <paramref name="table"/> is longer than 128
    /// UTF-16 code units.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed.</exception>
    /// <exception cref="InvalidOperationException">The transaction has ended or is not
    /// ReadCommitted, or an ambient transaction is current.</exception>
    public static async Task<InboxBacklogSnapshot> ReadBacklogAsync(
        DbTransaction transaction,
        StorageTable table,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);

        string quoted = SqlServerSql.Quote(table);
        DriverTransaction.RequireReadCommitted(transaction, "Inbox diagnostics");

        // Each subquery repeats one filtered index's predicate, so the planner can use the pending and
        // dead-letter indexes and pass over the processed rows that retention keeps. With many waiting
        // rows it can still choose a scan of the table for them. The dead-letter index doesn't hold
        // processed_at, so SQL Server looks each dead letter up in the table. From some hundred of them it
        // would scan the whole table instead: the range that every key is in and FORCESEEK keep it from
        // that. The outer join gives the time also when there is no work:
        // one row without a subscription.
        await using var command = SqlServerSql.Command(
            transaction,
            $"""
            {SqlServerSql.DeclareNow}
            SELECT {SqlServerSql.Now}, work.subscription_key, work.waiting, work.overdue,
                work.dead_letters, work.oldest_waiting
            FROM (SELECT 1 AS one) AS observed
            LEFT JOIN (
                SELECT COALESCE(pending.subscription_key, stopped.subscription_key) AS subscription_key,
                    COALESCE(pending.total, 0) AS waiting, COALESCE(pending.overdue, 0) AS overdue,
                    COALESCE(stopped.total, 0) AS dead_letters, pending.oldest_waiting
                FROM (
                    SELECT subscription_key, COUNT_BIG(*) AS total,
                        COUNT_BIG(CASE WHEN available_at <= {SqlServerSql.Now} THEN 1 END) AS overdue,
                        MIN(received_at) AS oldest_waiting
                    FROM {quoted}
                    WHERE processed_at IS NULL AND dead_lettered_at IS NULL
                    GROUP BY subscription_key
                ) AS pending
                FULL JOIN (
                    SELECT subscription_key, COUNT_BIG(*) AS total
                    FROM {quoted} WITH (FORCESEEK)
                    WHERE subscription_key >= N'' AND processed_at IS NULL AND dead_lettered_at IS NOT NULL
                    GROUP BY subscription_key
                ) AS stopped ON stopped.subscription_key = pending.subscription_key
            ) AS work ON 1 = 1
            ORDER BY work.subscription_key
            """
        );
        var rows = await DriverRows.ReadAsync(command, Backlog, cancellationToken);
        return new(
            rows[0].ObservedAt,
            [.. rows.Select(row => row.Subscription).OfType<InboxSubscriptionBacklog>()]
        );
    }

    private static (DateTimeOffset ObservedAt, InboxSubscriptionBacklog? Subscription) Backlog(
        DbDataReader reader
    )
    {
        var observed = reader.GetFieldValue<DateTimeOffset>(0);
        return (
            observed,
            reader.IsDBNull(1)
                ? null
                : new InboxSubscriptionBacklog(
                    reader.GetString(1),
                    reader.GetInt64(2),
                    reader.GetInt64(3),
                    reader.GetInt64(4),
                    reader.IsDBNull(5) ? null : observed - reader.GetFieldValue<DateTimeOffset>(5)
                )
        );
    }
}
