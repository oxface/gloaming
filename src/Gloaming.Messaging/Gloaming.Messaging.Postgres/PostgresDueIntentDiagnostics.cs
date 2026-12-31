using System.Data.Common;
using Gloaming.AdoNet.StorageAuthoring;

namespace Gloaming.Messaging.Postgres;

/// <summary>Reads the backlog of a PostgreSQL due-intent table, without any registration.</summary>
public static class PostgresDueIntentDiagnostics
{
    /// <summary>Reads every scope's counts and earliest due instant at a single database statement
    /// time, on the caller's transaction.</summary>
    /// <remarks>
    /// Reads rows visible to the statement, including the caller's own uncommitted changes.
    /// For committed-only monitoring, use a separate ReadCommitted transaction with no pending writes.
    /// PostgreSQL grants and row-level security apply; EF query filters do not.
    /// Counts the pending occurrences of the whole table, those of the far future included. The partial
    /// index on them lets the database pass over the closed ones while the pending ones are few; with
    /// another distribution or plan it can read the whole table.
    /// </remarks>
    /// <param name="transaction">The caller's open ReadCommitted transaction.</param>
    /// <param name="table">The due-intent table.</param>
    /// <param name="cancellationToken">Cancels the statement.</param>
    /// <returns>The backlog of each scope that has pending occurrences, at the statement's database
    /// time.</returns>
    /// <exception cref="ArgumentException">A name in <paramref name="table"/> is longer than 63
    /// UTF-8 bytes.</exception>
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

        string quoted = PostgresSql.Quote(table);
        DriverTransaction.RequireReadCommitted(transaction, "Due-intent diagnostics");

        // The predicate is that of the partial index on pending occurrences, so the planner can pass
        // over the closed ones that retention keeps. With many pending ones it can still choose a scan of
        // the table. The outer join gives the time also when nothing is pending:
        // one row without a scope.
        await using var command = PostgresSql.Command(
            transaction,
            $"""
            SELECT statement_timestamp(), work.scope_key, work.pending, work.late, work.oldest_due
            FROM (SELECT 1) AS observed
            LEFT JOIN (
                SELECT scope_key, count(*) AS pending,
                    count(*) FILTER (WHERE due_at <= statement_timestamp()) AS late,
                    min(due_at) AS oldest_due
                FROM {quoted}
                WHERE state = 1
                GROUP BY scope_key
            ) AS work ON true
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
