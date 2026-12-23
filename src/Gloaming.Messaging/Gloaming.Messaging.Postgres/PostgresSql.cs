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

    // The two tables of one capability, which must differ.
    internal static (string Sets, string Contributions) QuotePair(
        StorageTable sets,
        StorageTable contributions
    )
    {
        string quotedSets = Quote(sets);
        string quotedContributions = Quote(contributions);
        if (quotedSets == quotedContributions)
            throw new ArgumentException(
                "Use different tables for contribution sets and contributions.",
                nameof(contributions)
            );

        return (quotedSets, quotedContributions);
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

    // Null binds SQL NULL typed as text; SQL casts any other optional value.
    internal static void Parameter(DbCommand command, string name, object? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value ?? DBNull.Value;
        if (value is null)
            parameter.DbType = DbType.String;

        command.Parameters.Add(parameter);
    }

    // Binds the ten envelope columns of a row that stores an outgoing message.
    internal static void EnvelopeParameters(DbCommand command, OutgoingMessage message)
    {
        Parameter(command, "id", message.MessageId);
        Parameter(command, "route", message.RouteKey);
        Parameter(command, "name", message.MessageName);
        Parameter(command, "schema", message.SchemaVersion);
        Parameter(command, "payload", message.Payload.GetRawText());
        Parameter(command, "tenant", message.TenantKey);
        Parameter(command, "correlation", message.CorrelationId);
        Parameter(command, "causation", message.CausationId);
        Parameter(command, "traceParent", message.TraceParent);
        Parameter(command, "traceState", message.TraceState);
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
