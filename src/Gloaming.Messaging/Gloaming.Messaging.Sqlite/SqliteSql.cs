using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace Gloaming.Messaging.Sqlite;

// The package's one command, quoting, clock, type-mapping and transaction rule. Commands are built
// on the base ADO.NET types and never set CommandTimeout, so each inherits the connection
// string's Default Timeout, which also bounds every wait for the database write lock.
internal static class SqliteSql
{
    // Database time is the host clock as integer Unix milliseconds. SQLite keeps 'now' constant
    // within one statement step; julianday is a double of whole milliseconds, so rounding
    // recovers them exactly.
    internal const string Now =
        "CAST(ROUND((julianday('now') - 2440587.5) * 86400000.0) AS INTEGER)";

    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

    // A schema is a database name on the connection (main, temp or an attached database).
    internal static string Quote(StorageTable table)
    {
        ArgumentNullException.ThrowIfNull(table);

        return Identifier(table.Schema) + "." + Identifier(table.Name);
    }

    internal static string Identifier(string name) =>
        "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    // An index is created in the table's database and names the table without a schema.
    internal static string Index(StorageTable table, string suffix) =>
        Identifier(table.Schema) + "." + Identifier(table.Name + "_" + suffix);

    // Microsoft.Data.Sqlite clears the connection of an ended transaction.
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

    // The caller's transaction for one operation, with no ambient transaction beside it. SQLite
    // transactions are serializable; operations that read before they write take the database
    // write lock first instead of checking an isolation level.
    internal static void RequireTransaction(DbTransaction transaction, string operation)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        if (System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException(
                $"{operation} requires the caller's open transaction without an ambient transaction."
            );
    }

    // A write that changes nothing: it takes the database write lock before the operation reads,
    // so a deferred caller transaction reads the last writer's commit and cannot later fail to
    // upgrade its read. A transaction that already holds the lock is unaffected.
    internal static async Task TakeWriteLockAsync(
        DbTransaction transaction,
        string table,
        CancellationToken cancellationToken
    )
    {
        await using var command = Command(
            transaction,
            $"UPDATE {table} SET revision = revision WHERE 0"
        );
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // Binds every value as the package maps it: GUIDs as lowercase D text, times as Unix
    // milliseconds, delays as whole milliseconds and text only when it round-trips. The driver
    // stores an unpaired surrogate as U+FFFD, which would make two different keys equal, so such
    // text fails here as PostgreSQL's strict UTF-8 rejects it.
    internal static void Parameter(DbCommand command, string name, object? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value switch
        {
            null => DBNull.Value,
            Guid id => Id(id),
            DateTimeOffset time => time.ToUnixTimeMilliseconds(),
            TimeSpan span => Milliseconds(span),
            string text => RequireText(text, name),
            _ => value,
        };
        command.Parameters.Add(parameter);
    }

    // Binds @code, @deadLetter and @delay for a role's accounting UPDATE.
    internal static void FailureParameters(DbCommand command, AccountedFailure failure)
    {
        Parameter(command, "code", failure.Code);
        Parameter(command, "deadLetter", failure.RetryDelay is null);
        Parameter(command, "delay", failure.RetryDelay ?? TimeSpan.Zero);
    }

    internal static string Id(Guid id) => id.ToString("D", CultureInfo.InvariantCulture);

    internal static Guid Id(DbDataReader reader, int ordinal) =>
        Guid.ParseExact(reader.GetString(ordinal), "D");

    internal static string? Text(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    internal static DateTimeOffset Time(DbDataReader reader, int ordinal) =>
        DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(ordinal));

    internal static DateTimeOffset? OptionalTime(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : Time(reader, ordinal);

    // Rounded up, so a positive lease or delay never becomes zero.
    private static long Milliseconds(TimeSpan span) =>
        span.Ticks / TimeSpan.TicksPerMillisecond
        + (span.Ticks % TimeSpan.TicksPerMillisecond > 0 ? 1 : 0);

    // A nonblank key that round-trips, checked before any SQL with the caller's parameter name.
    internal static void RequireKey(
        [NotNull] string? key,
        [CallerArgumentExpression(nameof(key))] string? paramName = null
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key, paramName);
        RequireText(key, paramName!);
    }

    // Text the package binds or compares must round-trip.
    internal static string RequireText(string text, string paramName)
    {
        try
        {
            _ = StrictUtf8.GetByteCount(text);
        }
        catch (EncoderFallbackException failure)
        {
            throw new ArgumentException(
                "SQLite would store this text's unpaired surrogate as U+FFFD; use text without one.",
                paramName,
                failure
            );
        }

        return text;
    }
}
