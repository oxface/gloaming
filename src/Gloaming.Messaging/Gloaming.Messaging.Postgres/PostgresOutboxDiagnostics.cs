using System.Data.Common;

namespace Gloaming.Messaging.Postgres;

/// <summary>Callable, read-only PostgreSQL observations of one outbox table, independent of dispatch and
/// recovery registration.</summary>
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
    /// <exception cref="InvalidOperationException">The transaction is not ReadCommitted, or an ambient
    /// transaction exists.</exception>
    public static async Task<OutboxBacklogSnapshot> ReadBacklogAsync(
        DbTransaction transaction,
        StorageTable table,
        string routeKey,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentException.ThrowIfNullOrWhiteSpace(routeKey);

        string quoted = PostgresSql.Quote(table);
        cancellationToken.ThrowIfCancellationRequested();
        PostgresSql.RequireTransaction(transaction, "Outbox diagnostics", readCommitted: true);
        await using var command = PostgresSql.Command(
            transaction,
            $"""
            WITH observed AS MATERIALIZED (SELECT statement_timestamp() AS at)
            SELECT observed.at, totals.*
            FROM observed CROSS JOIN LATERAL (
                SELECT
                    count(*) FILTER (WHERE dead_lettered_at IS NULL) AS pending,
                    count(*) FILTER (WHERE dead_lettered_at IS NULL AND available_at <= observed.at
                        AND (lease_until IS NULL OR lease_until <= observed.at)) AS eligible,
                    count(*) FILTER (WHERE dead_lettered_at IS NULL AND available_at > observed.at
                        AND (lease_until IS NULL OR lease_until <= observed.at)) AS delayed,
                    count(*) FILTER (WHERE dead_lettered_at IS NULL AND lease_until > observed.at) AS leased,
                    count(*) FILTER (WHERE dead_lettered_at IS NOT NULL) AS dead_letters,
                    min(queued_at) FILTER (WHERE dead_lettered_at IS NULL AND available_at <= observed.at
                        AND (lease_until IS NULL OR lease_until <= observed.at)) AS oldest_eligible
                FROM {quoted}
                WHERE destination = @route AND dispatched_at IS NULL
            ) totals
            """
        );
        PostgresSql.Parameter(command, "route", routeKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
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
            age < TimeSpan.Zero ? TimeSpan.Zero : age
        );
    }
}
