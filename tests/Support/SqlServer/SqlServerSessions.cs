using System.Data;
using System.Diagnostics;
using Microsoft.Data.SqlClient;

namespace Gloaming.Tests.Infrastructure;

// Observes the sessions of one SQL Server database. Seeing a session wait for a lock proves the race
// that a test sets up; a pause would only make it likely.
public static class SqlServerSessions
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    // Waits until a client's session of the connection's database, or the given one, waits for a
    // lock. The server's own sessions wait for locks too and do not count: its ghost cleanup, for
    // example, waits for the CREATE DATABASE of another test.
    public static async Task WaitForBlockedAsync(
        string connection,
        int? sessionId = null,
        CancellationToken cancellationToken = default
    )
    {
        await using var observer = new SqlConnection(connection);
        await observer.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            SELECT COUNT(*) FROM sys.dm_exec_requests AS r
                JOIN sys.dm_exec_sessions AS s ON s.session_id = r.session_id
            WHERE r.database_id = DB_ID() AND r.blocking_session_id <> 0 AND r.wait_type LIKE 'LCK%'
                AND s.is_user_process = 1
                AND (@session IS NULL OR r.session_id = @session)
            """,
            observer
        );
        command.Parameters.Add(
            new SqlParameter("session", SqlDbType.Int)
            {
                Value = (object?)sessionId ?? DBNull.Value,
            }
        );
        long started = Stopwatch.GetTimestamp();
        while ((int)(await command.ExecuteScalarAsync(cancellationToken))! == 0)
        {
            if (Stopwatch.GetElapsedTime(started) > Limit)
                throw new TimeoutException(
                    $"{(sessionId is null ? "No session" : $"Session {sessionId} never")} waited for a lock "
                        + $"within {Limit.TotalSeconds} s. The database's running requests:\n"
                        + await DescribeAsync(observer, cancellationToken)
                );

            await Task.Delay(20, cancellationToken);
        }
    }

    private static async Task<string> DescribeAsync(
        SqlConnection observer,
        CancellationToken cancellationToken
    )
    {
        await using var command = new SqlCommand(
            """
            SELECT COALESCE(STRING_AGG(CONCAT(CAST(r.session_id AS nvarchar(max)), ': ', r.status,
                ', waits for ', COALESCE(r.wait_type, 'nothing'), ' of ', r.blocking_session_id, ', ',
                LEFT(t.text, 200)), CHAR(10)), 'none')
            FROM sys.dm_exec_requests AS r OUTER APPLY sys.dm_exec_sql_text(r.sql_handle) AS t
            WHERE r.database_id = DB_ID() AND r.session_id <> @@SPID
            """,
            observer
        );
        return (string)(await command.ExecuteScalarAsync(cancellationToken))!;
    }
}
