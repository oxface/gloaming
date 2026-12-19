using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Gloaming.Messaging.SqlServer;

// The package's one command, quoting, clock and transaction rule. Commands are built on the base
// ADO.NET types and never set CommandTimeout, so each inherits the connection string's Command
// Timeout.
internal static class SqlServerSql
{
    // The database clock in UTC. SQL Server evaluates it once per statement, so every reference
    // in one statement sees the same instant. Stored times stay in UTC, which continuations need.
    internal const string Now = "SWITCHOFFSET(SYSDATETIMEOFFSET(), '+00:00')";

    // Code points compare exactly; = still ignores trailing spaces, as under every collation.
    internal const string KeyCollation = "Latin1_General_100_BIN2";

    // Route, subscription and producer keys, in UTF-16 code units. Two keys and the message id make
    // the inbox's clustered primary key, which SQL Server limits to 900 bytes: 816 at this length,
    // 1,040 at the 256 that envelope admission allows.
    internal const int MaximumKeyLength = 200;

    // SQL Server identifiers hold at most 128 characters; a longer name fails every statement.
    private const int MaximumIdentifierLength = 128;

    internal static string Quote(StorageTable table)
    {
        ArgumentNullException.ThrowIfNull(table);
        Identifier(table.Schema, nameof(table));
        Identifier(table.Name, nameof(table));

        return Bracket(table.Schema) + "." + Bracket(table.Name);
    }

    private static string Bracket(string identifier) =>
        "[" + identifier.Replace("]", "]]", StringComparison.Ordinal) + "]";

    private static void Identifier(string identifier, string paramName)
    {
        if (identifier.Length > MaximumIdentifierLength)
            throw new ArgumentException(
                "Use SQL Server identifiers of at most 128 characters.",
                paramName
            );
    }

    // A nonblank key the tables hold, checked before any SQL with the caller's parameter name. A
    // longer key would fail the statement with truncation error 2628, which a caller cannot tell
    // from a storage failure; refused here, it reads as admission refuses an envelope.
    internal static void RequireKey(
        [NotNull] string? key,
        [CallerArgumentExpression(nameof(key))] string? paramName = null
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key, paramName);
        if (key.Length > MaximumKeyLength)
            throw new ArgumentException(
                $"SQL Server route, subscription and producer keys hold at most {MaximumKeyLength} UTF-16 code units; use a shorter key.",
                paramName
            );
    }

    // SqlClient clears the connection of an ended transaction.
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
    // ReadCommitted where the operation depends on per-statement visibility and locking hints.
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

    // The rows the command's one statement changed. ExecuteNonQuery's count is -1 under SET
    // NOCOUNT ON, which a pooled session or the server's user options can leave on, and includes
    // the rows a trigger's statements change. @@ROWCOUNT, read in the same batch, counts the
    // statement alone either way. A failing statement still throws.
    internal static async Task<int> ExecuteCountAsync(
        DbCommand command,
        CancellationToken cancellationToken
    )
    {
        command.CommandText += ";\nSELECT @@ROWCOUNT;";
        return (int)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    // Null binds SQL NULL typed as text; callers pass null only for optional text values. Text is
    // declared nvarchar(4000), or nvarchar(max) past 4,000 UTF-16 code units, never the value's
    // own length, so a statement doesn't compile a cached plan per combination of value lengths.
    internal static void Parameter(DbCommand command, string name, object? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value ?? DBNull.Value;
        if (value is null or string)
        {
            parameter.DbType = DbType.String;
            parameter.Size = value is string { Length: > 4000 } ? -1 : 4000;
        }

        command.Parameters.Add(parameter);
    }

    // A SQL expression for start + span, exact to the 100 ns that datetimeoffset(7) and TimeSpan
    // share. DATEADD takes an int, so the span is bound as whole days, milliseconds and the
    // remaining nanoseconds. A sum past the year 9999 fails the statement.
    internal static string Later(DbCommand command, string name, string start, TimeSpan span)
    {
        long ticks = span.Ticks;
        Parameter(command, name + "Days", (int)(ticks / TimeSpan.TicksPerDay));
        ticks %= TimeSpan.TicksPerDay;
        Parameter(command, name + "Ms", (int)(ticks / TimeSpan.TicksPerMillisecond));
        Parameter(
            command,
            name + "Ns",
            (int)(ticks % TimeSpan.TicksPerMillisecond * TimeSpan.NanosecondsPerTick)
        );
        return $"DATEADD(nanosecond, @{name}Ns, DATEADD(millisecond, @{name}Ms, DATEADD(day, @{name}Days, {start})))";
    }

    // Binds @code and @deadLetter and returns the available-time expression for a role's
    // accounting UPDATE: unchanged when dead-lettered, otherwise now plus the retry delay.
    internal static string FailureParameters(DbCommand command, AccountedFailure failure)
    {
        Parameter(command, "code", failure.Code);
        Parameter(command, "deadLetter", failure.RetryDelay is null);
        return failure.RetryDelay is { } delay
            ? Later(command, "delay", Now, delay)
            : "available_at";
    }

    internal static string? Text(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    internal static DateTimeOffset? Time(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetFieldValue<DateTimeOffset>(ordinal);
}
