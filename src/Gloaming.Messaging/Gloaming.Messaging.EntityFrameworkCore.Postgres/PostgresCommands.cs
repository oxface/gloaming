using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.EntityFrameworkCore.Postgres;

// Native command construction shared by the fixed-table stores. Commands run on the
// transaction's connection inside that transaction, with the context's command timeout or 30
// seconds.
internal static class PostgresCommands
{
    internal static int Timeout(DbContext database) => database.Database.GetCommandTimeout() ?? 30;

    internal static DbCommand Create(DbTransaction transaction, int timeout, string sql)
    {
        // SqlClient and Microsoft.Data.Sqlite clear the connection of an ended transaction;
        // Npgsql keeps it and refuses the command itself.
        var connection = transaction.Connection
            ?? throw new InvalidOperationException("The caller's transaction has ended.");
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.CommandTimeout = timeout;
        return command;
    }

    // The caller's transaction for one operation: open, ReadCommitted where the operation
    // depends on per-statement snapshots, and no ambient transaction beside it.
    internal static void RequireTransaction(
        DbTransaction transaction,
        string operation,
        bool readCommitted
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        if (
            System.Transactions.Transaction.Current is not null
            || (readCommitted && transaction.IsolationLevel != IsolationLevel.ReadCommitted)
        )
            throw new InvalidOperationException(
                readCommitted
                    ? $"{operation} requires the caller's open ReadCommitted transaction without an ambient transaction."
                    : $"{operation} requires the caller's open transaction without an ambient transaction."
            );
    }

    // Null binds SQL NULL typed as text; callers pass null only for optional text values.
    internal static void Parameter(DbCommand command, string name, object? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value ?? DBNull.Value;
        if (value is null)
            parameter.DbType = DbType.String;

        command.Parameters.Add(parameter);
    }
}
