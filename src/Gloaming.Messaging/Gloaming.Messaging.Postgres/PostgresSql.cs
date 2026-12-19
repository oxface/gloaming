using System.Data;
using System.Data.Common;
using System.Text;
using Npgsql;

namespace Gloaming.Messaging.Postgres;

// The package's one command, quoting and transaction rule. Commands are built on the base ADO.NET
// types and never set CommandTimeout, so each inherits the connection string's Command Timeout.
internal static class PostgresSql
{
    // NpgsqlCommandBuilder always quotes; PostgreSQL truncates identifiers longer than 63 bytes,
    // which would silently alias two configured tables.
    internal static string Quote(StorageTable table)
    {
        ArgumentNullException.ThrowIfNull(table);
        Identifier(table.Schema, nameof(table));
        Identifier(table.Name, nameof(table));

        using var builder = new NpgsqlCommandBuilder();
        return builder.QuoteIdentifier(table.Schema) + "." + builder.QuoteIdentifier(table.Name);
    }

    private static void Identifier(string identifier, string paramName)
    {
        if (Encoding.UTF8.GetByteCount(identifier) > 63)
            throw new ArgumentException(
                "Use PostgreSQL identifiers of at most 63 UTF-8 bytes.",
                paramName
            );
    }

    // SqlClient and Microsoft.Data.Sqlite clear the connection of an ended transaction; Npgsql
    // keeps it and refuses the command itself.
    internal static DbCommand Command(DbTransaction transaction, string sql) =>
        Command(
            transaction.Connection
                ?? throw new InvalidOperationException("The caller's transaction has ended."),
            transaction,
            sql
        );

    internal static DbCommand Command(
        DbConnection connection,
        DbTransaction transaction,
        string sql
    )
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }

    // The caller's transaction for one operation: no ambient transaction beside it, and
    // ReadCommitted where the operation depends on per-statement snapshots.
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

    // Binds @code, @deadLetter and @delay for a role's accounting UPDATE.
    internal static void FailureParameters(DbCommand command, AccountedFailure failure)
    {
        Parameter(command, "code", failure.Code);
        Parameter(command, "deadLetter", failure.RetryDelay is null);
        Parameter(command, "delay", failure.RetryDelay ?? TimeSpan.Zero);
    }

    internal static string? Text(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    internal static DateTimeOffset? Time(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetFieldValue<DateTimeOffset>(ordinal);
}
