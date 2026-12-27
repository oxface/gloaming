using System.Data.Common;
using System.Globalization;
using Gloaming.Messaging.StorageAuthoring;

namespace Gloaming.Messaging.Sqlite;

// The package's one command, quoting, clock, type-mapping and transaction rule. Commands are built
// on the base ADO.NET types and never set CommandTimeout, so each inherits the connection's
// default timeout, which also bounds every wait for the database write lock.
internal static class SqliteSql
{
    // Database time is the host clock as integer Unix milliseconds. SQLite keeps 'now' constant
    // within one statement step; julianday is a double of whole milliseconds, so rounding
    // recovers them exactly.
    internal const string Now =
        "CAST(ROUND((julianday('now') - 2440587.5) * 86400000.0) AS INTEGER)";

    // The GLOB pattern of the text that Id writes. A statement finds a row by that text, so a row
    // in another form would be read and never found again. GLOB compares case.
    internal const string IdPattern =
        "replace('hhhhhhhh-hhhh-hhhh-hhhh-hhhhhhhhhhhh', 'h', '[0-9a-f]')";

    // A schema is a database name on the connection (main, temp or an attached database).
    internal static string Quote(StorageTable table)
    {
        ArgumentNullException.ThrowIfNull(table);

        return Identifier(table.Schema) + "." + Identifier(table.Name);
    }

    // The two tables of one capability. SQLite resolves a foreign key inside one database, so the
    // referenced table must have the same schema.
    internal static (string Sets, string Contributions) QuotePair(
        StorageTable sets,
        StorageTable contributions
    )
    {
        string quotedSets = Quote(sets);
        string quotedContributions = Quote(contributions);
        if (quotedSets == quotedContributions || sets.Schema != contributions.Schema)
            throw new ArgumentException(
                "Use different tables of one schema for contribution sets and contributions.",
                nameof(contributions)
            );

        return (quotedSets, quotedContributions);
    }

    internal static string Identifier(string name) =>
        "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    // An index is created in the table's database and names the table without a schema.
    internal static string Index(StorageTable table, string suffix) =>
        Identifier(table.Schema) + "." + Identifier(table.Name + "_" + suffix);

    // Microsoft.Data.Sqlite clears the connection of an ended transaction.
    internal static DbCommand Command(DbTransaction transaction, string sql)
    {
        var connection = transaction.Connection
            ?? throw new InvalidOperationException("The caller's transaction has ended.");
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }

    // The caller's open transaction for one operation, with no ambient transaction beside it.
    // SQLite transactions are serializable; operations that read before they write take the
    // database write lock first instead of checking an isolation level.
    internal static void RequireTransaction(DbTransaction transaction, string operation)
    {
        if (System.Transactions.Transaction.Current is not null || transaction.Connection is null)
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
        string column,
        CancellationToken cancellationToken
    )
    {
        await using var command = Command(
            transaction,
            $"UPDATE {table} SET {column} = {column} WHERE 0"
        );
        await DatabaseCancellation.RunAsync(command.ExecuteNonQueryAsync, cancellationToken);
    }

    // Binds every value as the package maps it: GUIDs as lowercase D text, times as Unix
    // milliseconds and delays as whole milliseconds. Text arrives admitted: the envelopes,
    // MessagingStorageRules.AdmitKey and MessagingFailureRules.AdmitCode refuse an unpaired
    // surrogate, which the driver would store as U+FFFD.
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
            _ => value,
        };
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

    internal static string Id(Guid id) => id.ToString("D", CultureInfo.InvariantCulture);

    // Reads an identifier of the table, selected under its column's name, which the message
    // repeats. The table's checks refuse other text, but GLOB stops at a NUL, and a table can lack
    // them.
    internal static Guid Id(DbDataReader reader, int ordinal, string table) =>
        Guid.TryParseExact(reader.GetString(ordinal), "D", out var id)
            ? id
            : throw new InvalidDataException(
                $"The stored {reader.GetName(ordinal)} of table {table} cannot be read as an identifier."
            );

    internal static string? Text(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    internal static DateTimeOffset Time(DbDataReader reader, int ordinal) =>
        DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(ordinal));

    internal static DateTimeOffset? OptionalTime(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : Time(reader, ordinal);

    // A due instant is the caller's, stored exactly: Unix microseconds, the finest it can have.
    internal static long Microseconds(DateTimeOffset instant) =>
        (instant - DateTimeOffset.UnixEpoch).Ticks / TimeSpan.TicksPerMicrosecond;

    internal static DateTimeOffset FromMicroseconds(long microseconds) =>
        DateTimeOffset.UnixEpoch.AddTicks(microseconds * TimeSpan.TicksPerMicrosecond);

    // Rounded up, so a positive lease or delay never becomes zero.
    private static long Milliseconds(TimeSpan span) =>
        span.Ticks / TimeSpan.TicksPerMillisecond
        + (span.Ticks % TimeSpan.TicksPerMillisecond > 0 ? 1 : 0);
}
