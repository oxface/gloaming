using System.Data.Common;

namespace Gloaming.Messaging.SqlServer;

/// <summary>Callable, read-only SQL Server observations of one outbox table, independent of dispatch and
/// recovery registration.</summary>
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
    /// <exception cref="InvalidOperationException">The transaction is not ReadCommitted, or an ambient
    /// transaction exists.</exception>
    /// <exception cref="ArgumentException">A key is blank or longer than 200 characters.</exception>
    public static async Task<OutboxBacklogSnapshot> ReadBacklogAsync(
        DbTransaction transaction,
        StorageTable table,
        string routeKey,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(table);
        SqlServerSql.RequireKey(routeKey);

        string quoted = SqlServerSql.Quote(table);
        cancellationToken.ThrowIfCancellationRequested();
        SqlServerSql.RequireTransaction(transaction, "Outbox diagnostics", readCommitted: true);
        await using var command = SqlServerSql.Command(
            transaction,
            $"""
            DECLARE @at datetimeoffset(7) = {SqlServerSql.Now};
            SELECT @at,
                COUNT_BIG(CASE WHEN dead_lettered_at IS NULL THEN 1 END),
                COUNT_BIG(CASE WHEN dead_lettered_at IS NULL AND available_at <= @at
                    AND (lease_until IS NULL OR lease_until <= @at) THEN 1 END),
                COUNT_BIG(CASE WHEN dead_lettered_at IS NULL AND available_at > @at
                    AND (lease_until IS NULL OR lease_until <= @at) THEN 1 END),
                COUNT_BIG(CASE WHEN dead_lettered_at IS NULL AND lease_until > @at THEN 1 END),
                COUNT_BIG(CASE WHEN dead_lettered_at IS NOT NULL THEN 1 END),
                MIN(CASE WHEN dead_lettered_at IS NULL AND available_at <= @at
                    AND (lease_until IS NULL OR lease_until <= @at) THEN queued_at END)
            FROM {quoted}
            WHERE destination = @route AND dispatched_at IS NULL
            """
        );
        SqlServerSql.Parameter(command, "route", routeKey);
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
