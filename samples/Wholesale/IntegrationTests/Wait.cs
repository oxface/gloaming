using System.Runtime.CompilerServices;
using Npgsql;

namespace Gloaming.Samples.Wholesale.IntegrationTests;

// The timeouts bound a hang; they do not measure speed.
internal static class Wait
{
    // The condition gets a token that the timeout cancels, so a call that hangs ends there too.
    internal static async Task EventuallyAsync(
        Func<CancellationToken, Task<bool>> condition,
        TimeSpan timeout,
        CancellationToken token,
        [CallerArgumentExpression(nameof(condition))] string? expected = null
    )
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(token);
        bounded.CancelAfter(timeout);
        try
        {
            while (!await condition(bounded.Token))
                await Task.Delay(50, bounded.Token);
        }
        catch (OperationCanceledException error)
            when (bounded.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new TimeoutException($"Not reached within {timeout}: {expected}", error);
        }
    }

    // Waits until at least `sessions` sessions of the database wait for a lock.
    internal static Task UntilBlockedAsync(
        string connectionString,
        int sessions,
        CancellationToken token,
        string lockType = "%",
        string statement = "%"
    ) =>
        EventuallyAsync(
            async waiting =>
                await BlockedSessionsAsync(connectionString, waiting, lockType, statement)
                >= sessions,
            TimeSpan.FromSeconds(30),
            token,
            $"{sessions} sessions waiting for a lock like '{lockType}' in a statement like '{statement}'"
        );

    // PostgreSQL names the type of the awaited lock in wait_event. Each call reads on a connection
    // of its own, because a transaction keeps the statistics it read first.
    internal static Task<long> BlockedSessionsAsync(
        string connectionString,
        CancellationToken token,
        string lockType = "%",
        string statement = "%"
    ) =>
        Sql.CountAsync(
            connectionString,
            """
            SELECT count(*) FROM pg_stat_activity
            WHERE datname = current_database() AND wait_event_type = 'Lock'
                AND wait_event LIKE @lock AND query LIKE @statement
            """,
            token,
            new NpgsqlParameter("lock", lockType),
            new NpgsqlParameter("statement", statement)
        );
}
