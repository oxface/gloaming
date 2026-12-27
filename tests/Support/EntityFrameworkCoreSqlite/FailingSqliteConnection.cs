using System.Data;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Gloaming.Tests.Infrastructure;

// A connection on which SQLite itself fails one chosen statement, without a wait: a proof reaches
// each statement of an operation this way, also those that run after the operation took the write
// lock. The driver looked at the token before that statement, and the caller is cancelled only
// then.
public sealed class FailingSqliteConnection(string connectionString)
    : SqliteConnection(connectionString)
{
    private bool _reached;
    private bool _fails;
    private int _statement;
    private bool _afterFirstRow;
    private CancellationTokenSource? _caller;

    // Whether the exception is the chosen statement's: SQLITE_AUTH, or SQLITE_INTERRUPT for a later
    // row.
    public static bool Caused(Exception? failure) =>
        failure is SqliteException { SqliteErrorCode: raw.SQLITE_AUTH or raw.SQLITE_INTERRUPT };

    // Fails the statement with this number, counted from the next one, or else its reader when it
    // steps to the second row. Cancels the caller first, if one is given.
    public void FailAt(
        int statement,
        CancellationTokenSource? caller,
        bool afterFirstRow = false
    ) => (_statement, _caller, _afterFirstRow, _fails) = (statement, caller, afterFirstRow, true);

    // Cancels the caller during the statement with this number, which then succeeds, as one does
    // whose lock is released. What the operation does next is the proof.
    public void CancelDuring(int statement, CancellationTokenSource caller) =>
        (_statement, _caller, _afterFirstRow, _fails) = (statement, caller, false, false);

    public override SqliteCommand CreateCommand()
    {
        if (_statement == 0 || --_statement > 0)
            return base.CreateCommand();

        if (_afterFirstRow)
            return new InterruptedCommand
            {
                Connection = this,
                CommandTimeout = DefaultTimeout,
                Transaction = Transaction,
            };

        raw.sqlite3_set_authorizer(
            Handle,
            (object _, int _, utf8z _, utf8z _, utf8z _, utf8z _) =>
                Reach() && _fails ? raw.SQLITE_DENY : raw.SQLITE_OK,
            null!
        );
        return base.CreateCommand();
    }

    // Once.
    private bool Reach()
    {
        if (_reached)
            return false;

        _reached = true;
        _caller?.Cancel();
        return true;
    }

    // The driver steps to the first row when it executes the reader.
    private sealed class InterruptedCommand : SqliteCommand
    {
        public override SqliteDataReader ExecuteReader(CommandBehavior behavior)
        {
            var reader = base.ExecuteReader(behavior);
            var connection = (FailingSqliteConnection)Connection!;
            raw.sqlite3_progress_handler(
                connection.Handle,
                1,
                _ => connection.Reach() ? 1 : 0,
                null!
            );
            return reader;
        }
    }
}
