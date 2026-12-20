using System.Data;
using System.Data.Common;
using Npgsql;

namespace Gloaming.EventSourcing.Postgres;

// The package's one way to build a command and quote an identifier, after ADR 0050's ADO.NET
// convention. Commands set no CommandTimeout, so each inherits the connection string's Command
// Timeout.
internal static class PostgresFeedSql
{
    internal static DbCommand Command(
        DbConnection connection,
        DbTransaction? transaction,
        string sql
    )
    {
        if (connection is not NpgsqlConnection)
            throw new InvalidOperationException(
                "The PostgreSQL feed requires an Npgsql connection."
            );

        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }

    internal static DbCommand Command(DbTransaction transaction, string sql) =>
        Command(
            transaction.Connection
                ?? throw new InvalidOperationException("The caller's transaction has ended."),
            transaction,
            sql
        );

    // Null binds SQL NULL typed as text.
    internal static void Parameter(DbCommand command, string name, object? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value ?? DBNull.Value;
        if (value is null or string)
            parameter.DbType = DbType.String;
        command.Parameters.Add(parameter);
    }

    // Npgsql's quoting, which always double-quotes and doubles embedded double quotes.
    internal static string Quote(string identifier)
    {
        using var identifiers = new NpgsqlCommandBuilder();
        return identifiers.QuoteIdentifier(identifier);
    }

    internal static string Table(string schema, string table) => Quote(schema) + "." + Quote(table);
}
