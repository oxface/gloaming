using System.Data.Common;
using Microsoft.Data.Sqlite;

namespace Gloaming.EventSourcing.Sqlite;

// The package's one way to build a command and quote an identifier, after ADR 0050's ADO.NET
// convention. Commands set no CommandTimeout, so each inherits the connection's default timeout,
// which also bounds every wait for the database write lock.
internal static class SqliteFeedSql
{
    internal static DbCommand Command(
        DbConnection connection,
        DbTransaction? transaction,
        string sql
    )
    {
        if (connection is not SqliteConnection)
            throw new InvalidOperationException(
                "The SQLite feed requires a Microsoft.Data.Sqlite connection."
            );

        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }

    // Microsoft.Data.Sqlite clears the connection of an ended transaction.
    internal static DbCommand Command(DbTransaction transaction, string sql) =>
        Command(
            transaction.Connection
                ?? throw new InvalidOperationException("The caller's transaction has ended."),
            transaction,
            sql
        );

    internal static void Parameter(DbCommand command, string name, object? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value ?? DBNull.Value;
        command.Parameters.Add(parameter);
    }

    // Reads the installed feed's identity, selected under its column's name, which the message
    // repeats. No statement finds a row by it, so the table needs no check: either letter case is
    // read.
    internal static Guid FeedId(DbDataReader reader, int ordinal, string head) =>
        Guid.TryParseExact(reader.GetString(ordinal), "D", out var id)
            ? id
            : throw new InvalidDataException(
                $"The stored {reader.GetName(ordinal)} of table {head} cannot be read as an identifier."
            );

    internal static string Quote(string identifier) =>
        "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    // A table in a database on the connection: main, temp or an attached database.
    internal static string Table(string schema, string table) => Quote(schema) + "." + Quote(table);
}
