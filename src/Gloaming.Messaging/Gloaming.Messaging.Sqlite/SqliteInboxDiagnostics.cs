using System.Data.Common;
using Gloaming.AdoNet.StorageAuthoring;

namespace Gloaming.Messaging.Sqlite;

/// <summary>Reads the backlog of a SQLite inbox table, without any registration.</summary>
public static class SqliteInboxDiagnostics
{
    /// <summary>Reads every subscription's counts and oldest waiting age at a single database
    /// time, on the caller's transaction.</summary>
    /// <remarks>
    /// Reads the transaction's snapshot, including its own uncommitted changes; it takes no write lock.
    /// For committed-only monitoring, use a separate transaction with no pending writes.
    /// Counts the waiting and dead-lettered deliveries of the whole table. The partial indexes on them let
    /// the database pass over the processed ones while the counted ones are few; with another
    /// distribution or plan it can read the whole table.
    /// </remarks>
    /// <param name="transaction">The caller's open transaction.</param>
    /// <param name="table">The inbox table.</param>
    /// <param name="cancellationToken">Cancels the statement.</param>
    /// <returns>The backlog of each subscription that has any, at the statement's database
    /// time.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed.</exception>
    /// <exception cref="InvalidOperationException">The transaction has ended, or an ambient
    /// transaction is current.</exception>
    public static async Task<InboxBacklogSnapshot> ReadBacklogAsync(
        DbTransaction transaction,
        StorageTable table,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);

        string quoted = SqliteSql.Quote(table);
        DriverTransaction.RequireOpen(transaction, "Inbox diagnostics");

        // Each subquery repeats one partial index's predicate, so the planner can use the pending and
        // dead-letter indexes and pass over the processed rows that retention keeps. With many counted
        // rows it can still choose a scan of the table. The outer join
        // gives the time also when there is no work: one row without a subscription.
        //
        // SQLite promises one 'now' for one step of a statement, and each row of the result is a step,
        // so the time is stored once and every reference reads that.
        await using var command = SqliteSql.Command(
            transaction,
            $"""
            WITH observed AS MATERIALIZED (SELECT {SqliteSql.Now} AS at)
            SELECT observed.at, work.subscription_key, sum(work.waiting), sum(work.overdue),
                sum(work.dead_letters), min(work.oldest_waiting)
            FROM observed
            LEFT JOIN (
                SELECT subscription_key, count(*) AS waiting,
                    count(*) FILTER (WHERE available_at <= (SELECT at FROM observed)) AS overdue,
                    0 AS dead_letters, min(received_at) AS oldest_waiting
                FROM {quoted}
                WHERE processed_at IS NULL AND dead_lettered_at IS NULL
                GROUP BY subscription_key
                UNION ALL
                SELECT subscription_key, 0, 0, count(*), NULL
                FROM {quoted}
                WHERE processed_at IS NULL AND dead_lettered_at IS NOT NULL
                GROUP BY subscription_key
            ) AS work ON true
            GROUP BY work.subscription_key
            ORDER BY work.subscription_key
            """
        );
        await using var reader = await DatabaseCancellation.ExecuteReaderAsync(
            command,
            cancellationToken
        );
        List<InboxSubscriptionBacklog> backlogs = [];
        DateTimeOffset observed = default;
        while (await DatabaseCancellation.ReadAsync(reader, cancellationToken))
        {
            observed = SqliteSql.Time(reader, 0);
            if (!reader.IsDBNull(1))
                backlogs.Add(Backlog(reader, observed));
        }

        return new(observed, backlogs);
    }

    private static InboxSubscriptionBacklog Backlog(DbDataReader reader, DateTimeOffset observed) =>
        new(
            reader.GetString(1),
            reader.GetInt64(2),
            reader.GetInt64(3),
            reader.GetInt64(4),
            reader.IsDBNull(5) ? null : observed - SqliteSql.Time(reader, 5)
        );
}
