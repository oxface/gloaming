using System.Diagnostics;
using Npgsql;
using NpgsqlTypes;

namespace Gloaming.Tests.Infrastructure;

// Observes the sessions of one PostgreSQL database. Seeing a session wait for a lock proves the race
// that a test sets up; a pause would only make it likely.
public static class PostgreSqlSessions
{
    // Long enough for a child process on a loaded machine to start and reach its lock.
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    // Waits until at least `count` sessions of the connection's database wait for a lock, optionally
    // only those of one application or with one wait event (advisory, transactionid, tuple).
    public static async Task WaitForBlockedAsync(
        string connection,
        int count = 1,
        string? applicationName = null,
        string? waitEvent = null,
        CancellationToken cancellationToken = default
    )
    {
        await using var observer = new NpgsqlConnection(connection);
        await observer.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT count(*) FROM pg_stat_activity
            WHERE datname = current_database() AND wait_event_type = 'Lock'
              AND (@name IS NULL OR application_name = @name)
              AND (@event IS NULL OR wait_event = @event)
            """,
            observer
        );
        command.Parameters.AddWithValue(
            "name",
            NpgsqlDbType.Text,
            (object?)applicationName ?? DBNull.Value
        );
        command.Parameters.AddWithValue(
            "event",
            NpgsqlDbType.Text,
            (object?)waitEvent ?? DBNull.Value
        );
        long started = Stopwatch.GetTimestamp();
        while ((long)(await command.ExecuteScalarAsync(cancellationToken))! < count)
        {
            if (Stopwatch.GetElapsedTime(started) > Limit)
                throw new TimeoutException(
                    $"Fewer than {count} sessions waited for a lock within {Limit.TotalSeconds} s "
                        + $"(application {applicationName ?? "any"}, wait event {waitEvent ?? "any"}). "
                        + "The database's sessions:\n"
                        + await DescribeAsync(observer, cancellationToken)
                );

            await Task.Delay(20, cancellationToken);
        }
    }

    // For a lock on a catalog, which can keep another observer's query waiting too: only the holder
    // watches, until a session of its database waits for the relation. pg_locks covers the whole
    // server, and unlike pg_stat_activity it is read afresh within a transaction.
    public static async Task WaitForWaiterAsync(
        NpgsqlTransaction holding,
        string relation,
        Task waiting,
        CancellationToken cancellationToken = default
    )
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT EXISTS (SELECT 1 FROM pg_locks l JOIN pg_database d ON d.oid = l.database
                WHERE NOT l.granted AND l.relation = CAST(@relation AS regclass)
                  AND d.datname = current_database())
            """,
            holding.Connection,
            holding
        );
        command.Parameters.AddWithValue("relation", relation);
        long started = Stopwatch.GetTimestamp();
        while (!(bool)(await command.ExecuteScalarAsync(cancellationToken))!)
        {
            if (waiting.IsCompleted)
                throw new InvalidOperationException(
                    $"The call ended without waiting for {relation}.",
                    waiting.Exception
                );

            if (Stopwatch.GetElapsedTime(started) > Limit)
                throw new TimeoutException(
                    $"No session waited for {relation} within {Limit.TotalSeconds} s."
                );

            await Task.Delay(20, cancellationToken);
        }
    }

    private static async Task<string> DescribeAsync(
        NpgsqlConnection observer,
        CancellationToken cancellationToken
    )
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT coalesce(string_agg(format('%s %s: %s, waits for %s %s, %s',
                pid, application_name, state, wait_event_type, wait_event, left(query, 200)), E'\n'), 'none')
            FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid()
            """,
            observer
        );
        return (string)(await command.ExecuteScalarAsync(cancellationToken))!;
    }
}
