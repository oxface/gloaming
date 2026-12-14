using System.Data;
using System.Data.Common;
using Seam.Contracts;

namespace Seam.Postgres;

// The package's one command, quoting and error rule. Base ADO.NET types only.
public static class PostgresSql
{
    /// <summary>One quoting rule: double quotes, embedded quotes doubled.</summary>
    public static string Quote(StorageTable table) => $"{Identifier(table.Schema)}.{Identifier(table.Name)}";

    public static string Identifier(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";

    // One timeout rule: CommandTimeout is never set, so every command inherits the driver's
    // connection-string default ("Command Timeout" in Npgsql, 30 s unless configured).
    internal static DbCommand Command(DbConnection connection, DbTransaction? transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }

    internal static void Add(DbCommand command, string name, object? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value ?? DBNull.Value;
        if (value is null)
            parameter.DbType = DbType.String;
        command.Parameters.Add(parameter);
    }

    internal static DbConnection RequireConnection(DbTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        return transaction.Connection
            ?? throw new InvalidOperationException("The transaction has no connection.");
    }
}

/// <summary>One error classifier per database package. PostgreSQL reports SQLSTATE on the base type.</summary>
public static class PostgresErrors
{
    public static bool IsUniqueViolation(DbException exception) => exception.SqlState == "23505";

    public static bool IsSerializationFailure(DbException exception) =>
        exception.SqlState is "40001" or "40P01";
}
