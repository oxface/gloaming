using System.Data.Common;
using Gloaming.AdoNet.StorageAuthoring;

namespace Gloaming.Messaging.SqlServer;

/// <summary>Reads the backlog of a SQL Server due-intent table, without any registration.</summary>
public static class SqlServerDueIntentDiagnostics
{
    /// <summary>Reads every scope's counts and earliest due instant at a single database clock
    /// time, on the caller's transaction.</summary>
    /// <remarks>
    /// Reads rows visible to the statement, including the caller's own uncommitted changes. With
    /// <c>READ_COMMITTED_SNAPSHOT</c> off, the read can wait for other transactions' uncommitted writes
    /// to the table. For committed-only monitoring, use a separate ReadCommitted transaction
    /// with no pending writes. SQL Server permissions apply; EF query filters do not.
    /// With <c>READ_COMMITTED_SNAPSHOT</c> off, the read also locks as it goes and can mix states:
    /// some of the occurrences that are staged, released or suppressed meanwhile can be counted as
    /// before that and others as after it. With it on, the counts are of one snapshot plus the caller's
    /// own writes.
    /// Counts the pending occurrences of the whole table, those of the far future included. The filtered
    /// index on them lets the database pass over the closed ones while the pending ones are few; with
    /// another distribution or plan it can read the whole table.
    /// </remarks>
    /// <param name="transaction">The caller's open ReadCommitted transaction.</param>
    /// <param name="table">The due-intent table.</param>
    /// <param name="cancellationToken">Cancels the statement.</param>
    /// <returns>The backlog of each scope that has pending occurrences, at the statement's database
    /// time.</returns>
    /// <exception cref="ArgumentException">A name in <paramref name="table"/> is longer than 128
    /// UTF-16 code units.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed.</exception>
    /// <exception cref="InvalidOperationException">The transaction has ended or is not
    /// ReadCommitted, or an ambient transaction is current.</exception>
    public static async Task<DueIntentBacklogSnapshot> ReadBacklogAsync(
        DbTransaction transaction,
        StorageTable table,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);

        string quoted = SqlServerSql.Quote(table);
        DriverTransaction.RequireReadCommitted(transaction, "Due-intent diagnostics");

        // The predicate is that of the filtered index on pending occurrences, so the planner can pass
        // over the closed ones that retention keeps. With many pending ones it can still choose a scan of
        // the table. The outer join gives the time also when nothing is pending:
        // one row without a scope.
        await using var command = SqlServerSql.Command(
            transaction,
            $"""
            {SqlServerSql.DeclareNow}
            SELECT {SqlServerSql.Now}, work.scope_key, work.pending, work.late, work.oldest_due
            FROM (SELECT 1 AS one) AS observed
            LEFT JOIN (
                SELECT scope_key, COUNT_BIG(*) AS pending,
                    COUNT_BIG(CASE WHEN due_at <= {SqlServerSql.Now} THEN 1 END) AS late,
                    MIN(due_at) AS oldest_due
                FROM {quoted}
                WHERE state = 1
                GROUP BY scope_key
            ) AS work ON 1 = 1
            ORDER BY work.scope_key
            """
        );
        var rows = await DriverRows.ReadAsync(command, Backlog, cancellationToken);
        return new(
            rows[0].ObservedAt,
            [.. rows.Select(row => row.Scope).OfType<DueIntentScopeBacklog>()]
        );
    }

    private static (DateTimeOffset ObservedAt, DueIntentScopeBacklog? Scope) Backlog(
        DbDataReader reader
    )
    {
        var observed = reader.GetFieldValue<DateTimeOffset>(0);
        return (
            observed,
            reader.IsDBNull(1)
                ? null
                : new DueIntentScopeBacklog(
                    reader.GetString(1),
                    reader.GetInt64(2),
                    reader.GetInt64(3),
                    reader.GetFieldValue<DateTimeOffset>(4)
                )
        );
    }
}
