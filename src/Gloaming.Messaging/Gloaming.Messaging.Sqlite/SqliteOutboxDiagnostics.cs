using System.Data.Common;

namespace Gloaming.Messaging.Sqlite;

/// <summary>Callable, read-only SQLite observations of one outbox table, independent of dispatch and
/// recovery registration.</summary>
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
    /// <exception cref="InvalidOperationException">An ambient transaction exists.</exception>
    public static async Task<OutboxBacklogSnapshot> ReadBacklogAsync(
        DbTransaction transaction,
        StorageTable table,
        string routeKey,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(table);
        SqliteSql.RequireKey(routeKey);

        string quoted = SqliteSql.Quote(table);
        cancellationToken.ThrowIfCancellationRequested();
        SqliteSql.RequireTransaction(transaction, "Outbox diagnostics");
        // One aggregate row is computed in one statement step, so every 'now' below is one time.
        await using var command = SqliteSql.Command(
            transaction,
            $"""
            SELECT {SqliteSql.Now} AS observed,
                count(*) FILTER (WHERE dead_lettered_at IS NULL),
                count(*) FILTER (WHERE dead_lettered_at IS NULL AND available_at <= {SqliteSql.Now}
                    AND (lease_until IS NULL OR lease_until <= {SqliteSql.Now})),
                count(*) FILTER (WHERE dead_lettered_at IS NULL AND available_at > {SqliteSql.Now}
                    AND (lease_until IS NULL OR lease_until <= {SqliteSql.Now})),
                count(*) FILTER (WHERE dead_lettered_at IS NULL AND lease_until > {SqliteSql.Now}),
                count(*) FILTER (WHERE dead_lettered_at IS NOT NULL),
                min(queued_at) FILTER (WHERE dead_lettered_at IS NULL AND available_at <= {SqliteSql.Now}
                    AND (lease_until IS NULL OR lease_until <= {SqliteSql.Now}))
            FROM {quoted}
            WHERE destination = @route AND dispatched_at IS NULL
            """
        );
        SqliteSql.Parameter(command, "route", routeKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var observed = SqliteSql.Time(reader, 0);
        TimeSpan? age = reader.IsDBNull(6) ? null : observed - SqliteSql.Time(reader, 6);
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
