using System.Data;
using System.Data.Common;
using System.Text.Json;
using Gloaming.Json;
using Gloaming.Messaging.StorageAuthoring;

namespace Gloaming.Messaging.SqlServer;

// The package's one command, quoting, clock and transaction rule. Commands are built on the base
// ADO.NET types and never set CommandTimeout, so each inherits the connection string's Command
// Timeout.
internal static class SqlServerSql
{
    // The database clock in UTC, as the tables' DEFAULT clauses hold it. Stored times stay in
    // UTC, which continuations need.
    internal const string Clock = "SWITCHOFFSET(SYSDATETIMEOFFSET(), '+00:00')";

    // SQL Server reads the clock once for each reference, not once for each statement, so two
    // references in one statement can return different times. A command reads it once: DeclareNow
    // heads its text, and everything after it refers to Now.
    internal const string Now = "@now";
    internal const string DeclareNow = $"DECLARE {Now} datetimeoffset(7) = {Clock};";

    // Code points compare exactly; = still ignores trailing spaces, as under every collation.
    internal const string KeyCollation = "Latin1_General_100_BIN2";

    // The longest retry delay stored: a thousand years. A policy that returns more, such as
    // TimeSpan.MaxValue to park a message, means "never", and no message waits this long either. The
    // sum with the database clock stays within year 9999, the last one datetimeoffset holds.
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromDays(365_250);

    // SQL Server takes 2,100 parameters in one request. SqlClient sends a command that has any as a
    // call of sp_executesql, which uses two of them for the text and the declarations.
    internal const int MaxParameters = 2100 - 2;

    // The longest nvarchar that SQL Server declares with a length; longer text is nvarchar(max).
    private const int MaxSizedTextLength = 4000;

    internal static string Quote(StorageTable table)
    {
        ArgumentNullException.ThrowIfNull(table);
        Identifier(table.Schema, nameof(table));
        Identifier(table.Name, nameof(table));

        return Bracket(table.Schema) + "." + Bracket(table.Name);
    }

    // The clause that names a constraint in a table's DDL text, or nothing for a temporary table. In
    // tempdb the names of one session's temporary table would meet those of another's, and a
    // contained database refuses them, so the expected table of a verification has none. The name is
    // quoted here, where it enters the text, whatever the rule that builds it leaves in it.
    internal static string Constraint(string start, StorageTable table, string end = "") =>
        table.Name.StartsWith('#')
            ? ""
            : $"CONSTRAINT {Bracket(SqlServerConstraintName.Of(start, table.Name, end))} ";

    private static string Bracket(string identifier) =>
        "[" + identifier.Replace("]", "]]", StringComparison.Ordinal) + "]";

    private static void Identifier(string identifier, string paramName)
    {
        if (identifier.Length > SqlServerConstraintName.MaxIdentifierLength)
            throw new ArgumentException(
                "Use SQL Server identifiers of at most 128 characters.",
                paramName
            );
    }

    // SqlClient clears the connection of an ended transaction.
    internal static DbCommand Command(DbTransaction transaction, string sql)
    {
        var connection = transaction.Connection
            ?? throw new InvalidOperationException("The caller's transaction has ended.");
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }

    // The caller's transaction for one operation: open, no ambient transaction beside it, and
    // ReadCommitted where the operation depends on per-statement visibility and locking hints. An
    // ended transaction is recognized first, because SqlClient doesn't tell its isolation level.
    internal static void RequireTransaction(
        DbTransaction transaction,
        string operation,
        bool readCommitted
    )
    {
        if (
            System.Transactions.Transaction.Current is not null
            || transaction.Connection is null
            || (readCommitted && transaction.IsolationLevel != IsolationLevel.ReadCommitted)
        )
            throw new InvalidOperationException(
                readCommitted
                    ? $"{operation} requires the caller's open ReadCommitted transaction without an ambient transaction."
                    : $"{operation} requires the caller's open transaction without an ambient transaction."
            );
    }

    // SqlClient refuses only a transaction begun through its API. Inside one begun as SQL text the
    // dispatcher's would nest: its commit stores nothing, its rollback ends both, and the begin alone
    // already changes the caller's isolation level. Without a table in it, the query opens no
    // transaction under IMPLICIT_TRANSACTIONS.
    internal static async Task RequireNoTransactionAsync(
        DbConnection connection,
        CancellationToken cancellationToken
    )
    {
        const string refusal =
            "Dispatch requires an open connection without a transaction; the dispatcher begins its own transactions on it.";
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT @@TRANCOUNT";
        int open;
        try
        {
            open = (int)
                (
                    await DriverCallCancellation.RunAsync(
                        command.ExecuteScalarAsync,
                        cancellationToken
                    )
                )!;
        }
        // SqlClient refuses the query itself on a closed connection or beside its own transaction.
        catch (InvalidOperationException failure)
        {
            throw new InvalidOperationException(refusal, failure);
        }

        if (open != 0)
            throw new InvalidOperationException(refusal);
    }

    // The rows the command's last statement changed. ExecuteNonQuery's count is -1 under SET
    // NOCOUNT ON, which a pooled session or the server's user options can leave on, and includes
    // the rows a trigger's statements change. @@ROWCOUNT, read in the same batch, counts the
    // statement alone either way. It leaves through an output parameter: a result set that a
    // trigger returns arrives before anything the batch selects after the statement, so a selected
    // count would not be the first result. ExecuteNonQuery reads every result, so the parameter
    // has its value and a failing statement still throws.
    internal static async Task<int> ExecuteCountAsync(
        DbCommand command,
        CancellationToken cancellationToken
    )
    {
        var count = Output(command, "rowCount", DbType.Int32);
        command.CommandText += ";\nSET @rowCount = @@ROWCOUNT;";
        await DriverCallCancellation.RunAsync(command.ExecuteNonQueryAsync, cancellationToken);
        return (int)count.Value!;
    }

    // A value that the command assigns. ExecuteNonQuery reads every result, so the value is there when
    // it returns, whatever a trigger sent before it. Text is declared nvarchar(max), because a
    // shorter declaration would cut a longer value without an error.
    internal static DbParameter Output(DbCommand command, string name, DbType type)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = type;
        parameter.Direction = ParameterDirection.Output;
        if (type == DbType.String)
            parameter.Size = -1;

        command.Parameters.Add(parameter);
        return parameter;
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
            parameter.Size = value is string { Length: > MaxSizedTextLength }
                ? -1
                : MaxSizedTextLength;
        }

        command.Parameters.Add(parameter);
    }

    // The bytes of one uniqueidentifier.
    internal const int IdLength = 16;

    // Binds any number of IDs as one value, so that a command has one text for every number of them. A
    // list in JSON or text would need compatibility level 130 to be read, and a table type would
    // be an object in the consumer's database. SQL Server's binary form of a uniqueidentifier has the
    // byte order of Guid.TryWriteBytes, which is not the order of its text.
    internal static void Ids(DbCommand command, string name, IReadOnlyList<Guid> ids)
    {
        byte[] bytes = new byte[ids.Count * IdLength];
        for (int index = 0; index < ids.Count; index++)
            ids[index].TryWriteBytes(bytes.AsSpan(index * IdLength));

        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = DbType.Binary;
        // varbinary(max), whatever the value's length.
        parameter.Size = -1;
        parameter.Value = bytes;
        command.Parameters.Add(parameter);
    }

    // The ID at a position, from zero, of a value that Ids bound.
    internal static string IdAt(string ids, string position) =>
        $"CAST(SUBSTRING({ids}, {position} * {IdLength} + 1, {IdLength}) AS uniqueidentifier)";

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
    // accounting UPDATE: unchanged when dead-lettered, otherwise now plus the retry delay, which
    // MaxRetryDelay caps. Without the cap a longer delay would fail the statement, so the failure
    // would never be recorded.
    internal static string FailureParameters(DbCommand command, AccountedFailure failure)
    {
        Parameter(command, "code", failure.Code);
        Parameter(command, "deadLetter", failure.RetryDelay is null);
        return failure.RetryDelay is { } delay
            ? Later(command, "delay", Now, delay < MaxRetryDelay ? delay : MaxRetryDelay)
            : "available_at";
    }

    internal static string? Text(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    // The stored text of an admitted payload: its JSON text without the whitespace outside its
    // strings, which PostgreSQL's jsonb and SQLite's json() drop too. Strings, escapes and numbers
    // are copied as written, so the stored text is never longer than the text the store's budget
    // measured; re-serializing with an encoder would escape characters such as emoji, which can
    // triple their length.
    internal static string Payload(JsonElement payload) => JsonText.Compact(payload.GetRawText());

    internal static DateTimeOffset? OptionalTime(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetFieldValue<DateTimeOffset>(ordinal);
}
