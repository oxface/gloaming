using System.Data;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Gloaming.Tests.Infrastructure;

// A caller who cancels while SQLite's lock keeps its statement waiting. Microsoft.Data.Sqlite looks
// at the token before a statement and then waits in the calling thread, so nothing outside shows
// the wait. The token is cancelled from inside the call instead.
public static class SqliteLockWait
{
    // Another session that holds the whole database until it is disposed. Every writer waits for
    // it, and in a database without WAL every reader too. The waiter reads the schema before, so
    // that its next statement is compiled and then waits.
    public static async Task<SqliteConnection> HoldDatabaseAsync(
        SqliteConnection waiter,
        CancellationToken cancellationToken
    )
    {
        await using (var schema = waiter.CreateCommand())
        {
            schema.CommandText = "SELECT 1 FROM sqlite_schema";
            await schema.PrepareAsync(cancellationToken);
        }

        var holder = new SqliteConnection(waiter.ConnectionString);
        await holder.OpenAsync(cancellationToken);
        await using var hold = holder.CreateCommand();
        hold.CommandText = "BEGIN EXCLUSIVE";
        await hold.ExecuteNonQueryAsync(cancellationToken);
        return holder;
    }

    // Runs the operation on the waiter and cancels the caller once the lock has turned a statement
    // of it away: when that statement runs again, so the caller was not cancelled at its first
    // execution. The statement is the first one that names the main database, or a BEGIN
    // IMMEDIATE, which names none; one before it, such as a deferred BEGIN, takes no lock. The
    // statement waits for one second. An operation that opens the waiter itself gets the same on
    // the session it opens. Ends as the operation does, but refuses an end that no lock timeout
    // caused, because nothing waited then.
    public static async Task CancelOnceItWaitsAsync(
        SqliteConnection waiter,
        Func<Task> operation,
        CancellationTokenSource caller
    )
    {
        bool named = false;
        string? waiting = null;
        waiter.DefaultTimeout = 1;
        if (waiter.State == ConnectionState.Open)
            Watch();
        else
            waiter.StateChange += (_, change) =>
            {
                if (change.CurrentState == ConnectionState.Open)
                    Watch();
            };

        try
        {
            await operation();
        }
        catch (Exception failure) when (!HasLockTimeout(failure))
        {
            throw new InvalidOperationException("No lock timeout ended the operation.", failure);
        }

        void Watch()
        {
            raw.sqlite3_set_authorizer(
                waiter.Handle,
                (object _, int _, utf8z _, utf8z _, utf8z database, utf8z _) =>
                {
                    named |= database.utf8_to_string() == "main";
                    return raw.SQLITE_OK;
                },
                null!
            );
            raw.sqlite3_trace(
                waiter.Handle,
                (object _, utf8z statement) =>
                {
                    // The session runs more statements after the operation.
                    if (caller.IsCancellationRequested)
                        return;

                    string sql = statement.utf8_to_string();
                    if (waiting == sql)
                        caller.Cancel();
                    else if (
                        waiting is null
                        && (named || sql.StartsWith("BEGIN IMMEDIATE", StringComparison.Ordinal))
                    )
                        waiting = sql;
                },
                null!
            );
        }
    }

    private static bool HasLockTimeout(Exception? failure)
    {
        for (; failure is not null; failure = failure.InnerException)
            if (failure is SqliteException { SqliteErrorCode: raw.SQLITE_BUSY })
                return true;

        return false;
    }
}
