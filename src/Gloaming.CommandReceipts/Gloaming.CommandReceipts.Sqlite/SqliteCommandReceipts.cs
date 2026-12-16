using System.Data.Common;
using System.Globalization;

namespace Gloaming.CommandReceipts.Sqlite;

/// <summary>Logical-command receipts in one SQLite table, on the caller's transaction. The
/// database write lock, taken by the first statement, serializes every attempt.</summary>
public sealed class SqliteCommandReceipts
{
    private readonly string quoted;

    /// <summary>Binds the store to one table of a database (<c>main</c> or an attached
    /// database). Each name must be nonblank and contain no NUL.</summary>
    public SqliteCommandReceipts(string schema, string table = "command_receipts")
    {
        ValidateIdentifier(schema, nameof(schema));
        ValidateIdentifier(table, nameof(table));

        quoted = Quote(schema) + "." + Quote(table);
    }

    /// <summary>The table's DDL, for the consumer to copy into a migration it owns. The
    /// operation ID is lowercase <c>D</c> text.</summary>
    public string CreateTableSql() => $"""
        CREATE TABLE {quoted} (
            scope_key TEXT NOT NULL,
            operation TEXT NOT NULL,
            operation_id TEXT NOT NULL,
            format_version INTEGER NOT NULL CHECK (format_version > 0),
            input TEXT NOT NULL,
            result TEXT NOT NULL,
            PRIMARY KEY (scope_key, operation, operation_id)
        ) STRICT;
        """;

    /// <summary>Takes the database write lock, compares retained input ordinally, and returns
    /// the original result, or null when the caller may decide and retain. The transaction must
    /// be active and must not have read before this call unless it already holds the write lock;
    /// the caller owns authorization and commit.</summary>
    public async Task<CommandReceiptContent?> AcquireAsync(
        DbTransaction transaction,
        CommandReceiptKey key,
        string input,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(input);

        var connection = Connection(transaction);
        // A deferred transaction takes the write lock here, before it reads, so the read sees
        // the previous writer's commit. Without the lock it could read and then fail to upgrade.
        await using (
            var command = Command(
                connection,
                transaction,
                $"UPDATE {quoted} SET scope_key = scope_key WHERE 0"
            )
        )
            await command.ExecuteNonQueryAsync(cancellationToken);

        await using var read = Command(
            connection,
            transaction,
            $"SELECT format_version, input, result FROM {quoted} WHERE scope_key = @scope AND operation = @operation AND operation_id = @id"
        );
        AddKey(read, key);
        await using var reader = await read.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;

        if (!string.Equals(reader.GetString(1), input, StringComparison.Ordinal))
            throw new CommandReceiptConflictException();

        return new(reader.GetInt32(0), reader.GetString(2));
    }

    /// <summary>Inserts the completed receipt on the transaction that acquired the key. It
    /// commits with the caller's business writes; commit only when every write in the
    /// transaction succeeded.</summary>
    public async Task RetainAsync(
        DbTransaction transaction,
        CommandReceiptKey key,
        string input,
        CommandReceiptContent result,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(result);

        await using var insert = Command(
            Connection(transaction),
            transaction,
            $"INSERT INTO {quoted} (scope_key, operation, operation_id, format_version, input, result) VALUES (@scope, @operation, @id, @version, @input, @result)"
        );
        AddKey(insert, key);
        Add(insert, "version", result.FormatVersion);
        Add(insert, "input", input);
        Add(insert, "result", result.Payload);
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    // Microsoft.Data.Sqlite clears the connection of a completed transaction.
    private static DbConnection Connection(DbTransaction transaction) =>
        transaction.Connection
        ?? throw new InvalidOperationException("The command receipt transaction has ended.");

    private static DbCommand Command(DbConnection connection, DbTransaction transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }

    // The ID is bound as text the package chooses, not in the driver's GUID format.
    private static void AddKey(DbCommand command, CommandReceiptKey key)
    {
        Add(command, "scope", key.ScopeKey);
        Add(command, "operation", key.Operation);
        Add(command, "id", key.OperationId.ToString("D", CultureInfo.InvariantCulture));
    }

    private static void Add(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private static string Quote(string identifier) =>
        "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private static void ValidateIdentifier(string identifier, string paramName)
    {
        ArgumentNullException.ThrowIfNull(identifier, paramName);

        if (
            string.IsNullOrWhiteSpace(identifier)
            || identifier.Contains('\0', StringComparison.Ordinal)
        )
            throw new ArgumentException(
                "Use a nonblank SQLite identifier with no NUL character.",
                paramName
            );
    }
}
