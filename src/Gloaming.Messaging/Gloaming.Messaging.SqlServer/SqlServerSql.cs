using System.Data;
using System.Data.Common;
using System.Text.Json;
using System.Text.RegularExpressions;
using Gloaming.Json;

namespace Gloaming.Messaging.SqlServer;

// The package's one command, quoting, clock and transaction rule. Commands are built on the base
// ADO.NET types and never set CommandTimeout, so each inherits the connection string's Command
// Timeout.
internal static partial class SqlServerSql
{
    // The database clock in UTC. SQL Server evaluates it once per statement, so every reference
    // in one statement sees the same instant. Stored times stay in UTC, which continuations need.
    internal const string Now = "SWITCHOFFSET(SYSDATETIMEOFFSET(), '+00:00')";

    // Code points compare exactly; = still ignores trailing spaces, as under every collation.
    internal const string KeyCollation = "Latin1_General_100_BIN2";

    // The longest retry delay stored: a thousand years. A policy that returns more, such as
    // TimeSpan.MaxValue to park a message, means "never", and no message waits this long either. The
    // sum with the database clock stays within year 9999, the last one datetimeoffset holds.
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromDays(365_250);

    // SQL Server identifiers hold at most 128 characters; a longer name fails every statement.
    private const int MaxIdentifierLength = 128;

    internal static string Quote(StorageTable table)
    {
        ArgumentNullException.ThrowIfNull(table);
        Identifier(table.Schema, nameof(table));
        Identifier(table.Name, nameof(table));

        return Bracket(table.Schema) + "." + Bracket(table.Name);
    }

    // Puts the table's name where a DDL text writes *, as in CONSTRAINT ck_*_lease. A name in
    // brackets stays as it is, whatever it holds. SQL Server keeps constraint names unique in a
    // schema. In tempdb the names of one session's temporary table would meet those of another's,
    // and a contained database refuses them, so the expected table of a verification has none.
    internal static string NameConstraints(StorageTable table, string sql) =>
        Constraint()
            .Replace(sql, constraint =>
            {
                if (constraint.Value.StartsWith('['))
                    return constraint.Value;

                string start = constraint.Groups["start"].Value;
                string end = constraint.Groups["end"].Value;
                return table.Name.StartsWith('#')
                    ? ""
                    : $"CONSTRAINT [{ConstraintName(start, table.Name, end)}] ";
            });

    // Gloaming.Messaging.EntityFrameworkCore.SqlServer has the same rule. A ] is left out, because
    // EF doesn't double it in the name of a default. The table's name is cut where the whole would
    // be too long, and never inside a character of two code units.
    private static string ConstraintName(string start, string table, string end)
    {
        table = table.Replace("]", "", StringComparison.Ordinal);
        int length = Math.Min(table.Length, MaxIdentifierLength - start.Length - end.Length);
        if (length < table.Length && char.IsHighSurrogate(table[length - 1]))
            length--;

        return start + table[..length] + end;
    }

    private static string Bracket(string identifier) =>
        "[" + identifier.Replace("]", "]]", StringComparison.Ordinal) + "]";

    private static void Identifier(string identifier, string paramName)
    {
        if (identifier.Length > MaxIdentifierLength)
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
                    await DatabaseCancellation.RunAsync(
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
        return (int)
            (await DatabaseCancellation.RunAsync(command.ExecuteScalarAsync, cancellationToken))!;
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

    internal static DateTimeOffset? Time(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetFieldValue<DateTimeOffset>(ordinal);

    [GeneratedRegex(@"\[(?:[^\]]|\]\])*\]|CONSTRAINT (?<start>\w+_)\*(?<end>\w*) ")]
    private static partial Regex Constraint();
}
