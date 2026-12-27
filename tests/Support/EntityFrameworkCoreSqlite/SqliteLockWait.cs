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

    // Runs the operation on the waiter, whose next statement cancels the caller while SQLite
    // compiles it and then waits for one second. An operation that opens the waiter itself gets the
    // same on the session it opens. Ends as the operation does, but refuses an end that no lock
    // timeout caused, because nothing waited then.
    public static Task CancelOnceItWaitsAsync(
        SqliteConnection waiter,
        Func<Task> operation,
        CancellationTokenSource caller
    ) =>
        RunAsync(waiter, operation, () =>
            raw.sqlite3_set_authorizer(
                waiter.Handle,
                (object _, int _, utf8z _, utf8z _, utf8z _, utf8z _) =>
                {
                    // The session compiles more statements after the operation.
                    if (!caller.IsCancellationRequested)
                        caller.Cancel();

                    return raw.SQLITE_OK;
                },
                null!
            )
        );

    // The same, but the caller is cancelled only after the lock has turned the statement away: when
    // the first statement that names the main database runs again. A statement before it may take
    // no lock, as in a transaction that the operation begins deferred.
    public static Task CancelOnceItRetriesAsync(
        SqliteConnection waiter,
        Func<Task> operation,
        CancellationTokenSource caller
    )
    {
        bool named = false;
        string? first = null;

        return RunAsync(waiter, operation, () =>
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
                    if (!named || caller.IsCancellationRequested)
                        return;

                    if (first is null)
                        first = statement.utf8_to_string();
                    else if (first == statement.utf8_to_string())
                        caller.Cancel();
                },
                null!
            );
        });
    }

    private static async Task RunAsync(SqliteConnection waiter, Func<Task> operation, Action watch)
    {
        waiter.DefaultTimeout = 1;
        if (waiter.State == ConnectionState.Open)
            watch();
        else
            waiter.StateChange += (_, change) =>
            {
                if (change.CurrentState == ConnectionState.Open)
                    watch();
            };

        try
        {
            await operation();
        }
        catch (Exception failure) when (!HasLockTimeout(failure))
        {
            throw new InvalidOperationException(
                "The operation did not wait for the lock.",
                failure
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
