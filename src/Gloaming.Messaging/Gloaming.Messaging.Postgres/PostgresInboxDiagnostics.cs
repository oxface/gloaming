using System.Data.Common;
using Gloaming.AdoNet.StorageAuthoring;

namespace Gloaming.Messaging.Postgres;

/// <summary>Reads the backlog of a PostgreSQL inbox table, without any registration.</summary>
public static class PostgresInboxDiagnostics
{
    /// <summary>Reads every subscription's counts and oldest waiting age at a single database statement
    /// time, on the caller's transaction.</summary>
    /// <remarks>
    /// Reads rows visible to the statement, including the caller's own uncommitted changes.
    /// For committed-only monitoring, use a separate ReadCommitted transaction with no pending writes.
    /// PostgreSQL grants and row-level security apply; EF query filters do not.
    /// Counts the waiting and dead-lettered deliveries of the whole table. The partial indexes on them let
    /// the database pass over the processed ones while the counted ones are few; with another
    /// distribution or plan it can read the whole table.
    /// </remarks>
    /// <param name="transaction">The caller's open ReadCommitted transaction.</param>
    /// <param name="table">The inbox table.</param>
    /// <param name="cancellationToken">Cancels the statement.</param>
    /// <returns>The backlog of each subscription that has any, at the statement's database
    /// time.</returns>
    /// <exception cref="ArgumentException">A name in <paramref name="table"/> is longer than 63
    /// UTF-8 bytes.</exception>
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

        string quoted = PostgresSql.Quote(table);
        DriverTransaction.RequireReadCommitted(transaction, "Inbox diagnostics");

        // Each subquery repeats one partial index's predicate, so the planner can use the pending and
        // dead-letter indexes and pass over the processed rows that retention keeps. With many counted
        // rows it can still choose a scan of the table. The outer join
        // gives the time also when there is no work: one row without a subscription.
        await using var command = PostgresSql.Command(
            transaction,
            $"""
            SELECT statement_timestamp(), work.subscription_key, work.waiting, work.overdue,
                work.dead_letters, work.oldest_waiting
            FROM (SELECT 1) AS observed
            LEFT JOIN (
                SELECT subscription_key, COALESCE(pending.total, 0) AS waiting,
                    COALESCE(pending.overdue, 0) AS overdue, COALESCE(stopped.total, 0) AS dead_letters,
                    pending.oldest_waiting
                FROM (
                    SELECT subscription_key, count(*) AS total,
                        count(*) FILTER (WHERE available_at <= statement_timestamp()) AS overdue,
                        min(received_at) AS oldest_waiting
                    FROM {quoted}
                    WHERE processed_at IS NULL AND dead_lettered_at IS NULL
                    GROUP BY subscription_key
                ) AS pending
                FULL JOIN (
                    SELECT subscription_key, count(*) AS total
                    FROM {quoted}
                    WHERE processed_at IS NULL AND dead_lettered_at IS NOT NULL
                    GROUP BY subscription_key
                ) AS stopped USING (subscription_key)
            ) AS work ON true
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
