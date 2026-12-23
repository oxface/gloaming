using System.Buffers.Binary;
using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace Gloaming.CommandReceipts.Postgres;

/// <summary>Logical-command receipts in one PostgreSQL table, on the caller's transaction. A
/// transaction advisory lock on the table and full key serializes attempts on one key. Acquire
/// requires an active ReadCommitted transaction.</summary>
public sealed class PostgresCommandReceipts : CommandReceiptStore
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly string schema;
    private readonly string table;
    private readonly string quoted;

    /// <summary>Binds the store to one table. Each name must be nonblank, contain no NUL and
    /// have at most 63 UTF-8 bytes, because PostgreSQL truncates a longer identifier and would
    /// alias differently locked names.</summary>
    /// <param name="schema">The table's schema.</param>
    /// <param name="table">The table's name.</param>
    /// <param name="maxTextBytes">The most UTF-8 bytes the store accepts of the comparison input
    /// and, separately, of the result payload.</param>
    /// <exception cref="ArgumentException">A name breaks the rule above.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxTextBytes"/> is not
    /// positive.</exception>
    public PostgresCommandReceipts(
        string schema,
        string table = "command_receipts",
        int maxTextBytes = DefaultMaxTextBytes
    )
        : base(maxTextBytes)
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
    public override string CreateTableSql() => $"""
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

    /// <inheritdoc />
    protected override async Task LockAsync(
        DbConnection connection,
        DbTransaction transaction,
        CommandReceiptKey key,
        CancellationToken cancellationToken
    )
    {
        // Each ReadCommitted statement reads a new snapshot, so the read after the lock sees the
        // previous holder's commit. A transaction snapshot could predate it.
        if (transaction.IsolationLevel != IsolationLevel.ReadCommitted)
            throw new InvalidOperationException(
                "Acquire a command receipt in a ReadCommitted transaction."
            );

        await using var command = Command(
            connection,
            transaction,
            "SELECT pg_advisory_xact_lock(@key)"
        );
        Add(command, "key", LockKey(key));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    protected override DbCommand ReadCommand(
        DbConnection connection,
        DbTransaction transaction,
        CommandReceiptKey key
    )
    {
        var read = Command(
            connection,
            transaction,
            $"SELECT format_version, input, result FROM {quoted} WHERE scope_key = @scope AND operation = @operation AND operation_id = @id"
        );
        AddKey(read, key);
        return read;
    }

    /// <inheritdoc />
    protected override DbCommand InsertCommand(
        DbConnection connection,
        DbTransaction transaction,
        CommandReceiptKey key,
        string input,
        CommandReceiptContent result
    )
    {
        var insert = Command(
            connection,
            transaction,
            $"INSERT INTO {quoted} (scope_key, operation, operation_id, format_version, input, result) VALUES (@scope, @operation, @id, @version, @input, @result)"
        );
        AddKey(insert, key);
        Add(insert, "version", result.FormatVersion);
        Add(insert, "input", input);
        Add(insert, "result", result.Payload);
        return insert;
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
