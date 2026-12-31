using System.Data.Common;
using Gloaming.AdoNet.StorageAuthoring;

namespace Gloaming.Messaging.Sqlite;

/// <summary>Reads the backlog of a SQLite due-intent table, without any registration.</summary>
public static class SqliteDueIntentDiagnostics
{
    /// <summary>Reads every scope's counts and earliest due instant at a single database
    /// time, on the caller's transaction.</summary>
    /// <remarks>
    /// Reads the transaction's snapshot, including its own uncommitted changes; it takes no write lock.
    /// For committed-only monitoring, use a separate transaction with no pending writes.
    /// Counts the pending occurrences of the whole table, those of the far future included. The partial
    /// index on them lets the database pass over the closed ones while the pending ones are few; with
    /// another distribution or plan it can read the whole table.
    /// </remarks>
    /// <param name="transaction">The caller's open transaction.</param>
    /// <param name="table">The due-intent table.</param>
    /// <param name="cancellationToken">Cancels the statement.</param>
    /// <returns>The backlog of each scope that has pending occurrences, at the statement's database
    /// time.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed.</exception>
    /// <exception cref="InvalidOperationException">The transaction has ended, or an ambient
    /// transaction is current.</exception>
    public static async Task<DueIntentBacklogSnapshot> ReadBacklogAsync(
        DbTransaction transaction,
        StorageTable table,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);

        string quoted = SqliteSql.Quote(table);
        DriverTransaction.RequireOpen(transaction, "Due-intent diagnostics");

        // The predicate is that of the partial index on pending occurrences, so the planner can pass
        // over the closed ones that retention keeps. With many pending ones it can still choose a scan of
        // the table. The outer join gives the time also when nothing is pending:
        // one row without a scope.
        //
        // SQLite promises one 'now' for one step of a statement, and each row of the result is a step,
        // so the time is stored once and every reference reads that.
        await using var command = SqliteSql.Command(
            transaction,
            $"""
            WITH observed AS MATERIALIZED (SELECT {SqliteSql.Now} AS at)
            SELECT observed.at, work.scope_key, work.pending, work.late, work.oldest_due
            FROM observed
            LEFT JOIN (
                SELECT scope_key, count(*) AS pending,
                    count(*) FILTER (WHERE due_at <= (SELECT at FROM observed) * 1000) AS late,
                    min(due_at) AS oldest_due
                FROM {quoted}
                WHERE state = 1
                GROUP BY scope_key
            ) AS work ON true
            ORDER BY work.scope_key
            """
        );
        await using var reader = await DatabaseCancellation.ExecuteReaderAsync(
            command,
            cancellationToken
        );
        List<DueIntentScopeBacklog> backlogs = [];
        DateTimeOffset observed = default;
        while (await DatabaseCancellation.ReadAsync(reader, cancellationToken))
        {
            observed = SqliteSql.Time(reader, 0);
            if (!reader.IsDBNull(1))
                backlogs.Add(Backlog(reader));
        }

        return new(observed, backlogs);
    }

    private static DueIntentScopeBacklog Backlog(DbDataReader reader) =>
        new(
            reader.GetString(1),
            reader.GetInt64(2),
            reader.GetInt64(3),
            SqliteSql.FromMicroseconds(reader.GetInt64(4))
        );
}
