using System.Buffers.Binary;
using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace Gloaming.CommandReceipts.Postgres;

/// <summary>Logical-command receipts in one PostgreSQL table, on the caller's transaction. A
/// transaction advisory lock on the table and full key serializes attempts on one key.</summary>
public sealed class PostgresCommandReceipts
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly string schema;
    private readonly string table;
    private readonly string quoted;

    /// <summary>Binds the store to one table. Each name must be nonblank, contain no NUL and
    /// have at most 63 UTF-8 bytes, because PostgreSQL truncates a longer identifier and would
    /// alias differently locked names.</summary>
    public PostgresCommandReceipts(string schema, string table = "command_receipts")
    {
        ValidateIdentifier(schema, nameof(schema));
        ValidateIdentifier(table, nameof(table));

        this.schema = schema;
        this.table = table;
        using var identifiers = new NpgsqlCommandBuilder();
        quoted = identifiers.QuoteIdentifier(schema) + "." + identifiers.QuoteIdentifier(table);
    }

    /// <summary>The table's DDL, for the consumer to copy into a migration it owns. The schema
    /// must already exist.</summary>
    public string CreateTableSql() => $"""
        CREATE TABLE {quoted} (
            scope_key character varying(256) COLLATE "C" NOT NULL,
            operation character varying(128) COLLATE "C" NOT NULL,
            operation_id uuid NOT NULL,
            format_version integer NOT NULL CHECK (format_version > 0),
            input text NOT NULL,
            result text NOT NULL,
            PRIMARY KEY (scope_key, operation, operation_id)
        );
        """;

    /// <summary>Waits for a same-key attempt, compares retained input ordinally, and returns the
    /// original result, or null when the caller may decide and retain. The transaction must be
    /// active and ReadCommitted; the caller owns authorization and commit.</summary>
    public async Task<CommandReceiptContent?> AcquireAsync(
        DbTransaction transaction,
        CommandReceiptKey key,
        string input,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(key);
        ValidateText(input, nameof(input));

        var connection = Connection(transaction);
        // Each ReadCommitted statement reads a new snapshot, so the read after the lock sees the
        // previous holder's commit. A transaction snapshot could predate it.
        if (transaction.IsolationLevel != IsolationLevel.ReadCommitted)
            throw new InvalidOperationException(
                "Acquire a command receipt in a ReadCommitted transaction."
            );

        await using (
            var command = Command(connection, transaction, "SELECT pg_advisory_xact_lock(@key)")
        )
        {
            Add(command, "key", LockKey(key));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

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
        ArgumentNullException.ThrowIfNull(result);
        ValidateText(input, nameof(input));
        ValidateText(result.Payload, nameof(result));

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

    // Protocol v1: fixed prefix, then five UTF-8 strings with signed 32-bit BE byte lengths.
    // GUID is lowercase D text. Interpret the first eight SHA-256 bytes as a signed BE integer.
    private long LockKey(CommandReceiptKey key)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("Gloaming.CommandReceipts/PostgreSQL/v1\0"u8);
        Span<byte> length = stackalloc byte[4];
        foreach (
            string field in new[]
            {
                schema,
                table,
                key.ScopeKey,
                key.Operation,
                key.OperationId.ToString("D"),
            }
        )
        {
            byte[] bytes = Utf8.GetBytes(field);
            BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
            hash.AppendData(length);
            hash.AppendData(bytes);
        }

        return BinaryPrimitives.ReadInt64BigEndian(hash.GetHashAndReset());
    }

    // Npgsql keeps the connection of a completed transaction and refuses its commands itself.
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

    private static void AddKey(DbCommand command, CommandReceiptKey key)
    {
        Add(command, "scope", key.ScopeKey);
        Add(command, "operation", key.Operation);
        Add(command, "id", key.OperationId);
    }

    private static void Add(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private static void ValidateText(string text, string paramName)
    {
        ArgumentNullException.ThrowIfNull(text, paramName);

        if (text.Contains('\0', StringComparison.Ordinal))
            throw new ArgumentException("PostgreSQL text cannot contain NUL.", paramName);
    }

    private static void ValidateIdentifier(string identifier, string paramName)
    {
        ArgumentNullException.ThrowIfNull(identifier, paramName);

        if (
            string.IsNullOrWhiteSpace(identifier)
            || identifier.Contains('\0', StringComparison.Ordinal)
            || Encoding.UTF8.GetByteCount(identifier) > 63
        )
            throw new ArgumentException(
                "Use a nonblank PostgreSQL identifier of at most 63 UTF-8 bytes with no NUL character.",
                paramName
            );
    }
}
