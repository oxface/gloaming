using System.Buffers.Binary;
using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using Gloaming.StorageVerification.StorageAuthoring;
using Npgsql;

namespace Gloaming.CommandReceipts.Postgres;

/// <summary>
/// Stores the receipts of logical commands in one PostgreSQL table, on the caller's transaction.
/// </summary>
/// <remarks>
/// A transaction advisory lock on the table and full key serializes attempts on one key.
/// Acquire requires an active ReadCommitted transaction.
/// </remarks>
public sealed class PostgresCommandReceipts : CommandReceiptStore
{
    private const int MaxIdentifierBytes = 63;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly string _schema;
    private readonly string _table;

    /// <summary>Binds the store to one table.</summary>
    /// <remarks>
    /// Each name must be nonblank, contain no NUL and have at most 63 UTF-8 bytes, because
    /// PostgreSQL truncates a longer identifier and would alias differently locked names.
    /// </remarks>
    /// <param name="schema">The table's schema.</param>
    /// <param name="table">The table's name.</param>
    /// <param name="maxTextBytes">
    /// The most UTF-8 bytes the store accepts of the comparison input and, separately, of the
    /// result payload.
    /// </param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="schema"/> or <paramref name="table"/> is null.
    /// </exception>
    /// <exception cref="ArgumentException">A name breaks the rule in the remarks.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="maxTextBytes"/> is not positive.
    /// </exception>
    public PostgresCommandReceipts(
        string schema,
        string table = "command_receipts",
        int maxTextBytes = DefaultMaxTextBytes
    )
        : base(Quote(schema, table), maxTextBytes)
    {
        _schema = schema;
        _table = table;
    }

    /// <summary>Gives the table's DDL, for the consumer to copy into a migration it owns.</summary>
    /// <remarks>
    /// The schema must already exist.
    /// </remarks>
    /// <returns>The <c>CREATE TABLE</c> statement.</returns>
    public override string CreateTableSql() => $"""
        CREATE TABLE {QuotedTable} (
            scope_key character varying(256) COLLATE "C" NOT NULL,
            operation character varying(128) COLLATE "C" NOT NULL,
            operation_id uuid NOT NULL,
            format_version integer NOT NULL CHECK (format_version > 0),
            input text NOT NULL,
            result text NOT NULL,
            PRIMARY KEY (scope_key, operation, operation_id)
        );
        """;

    /// <summary>Verifies that the live table has everything the DDL of
    /// <see cref="CreateTableSql"/> gives it, and changes nothing.</summary>
    /// <param name="connection">An open connection with no transaction on it, neither one begun
    /// through the driver nor one begun with SQL text.</param>
    /// <param name="cancellationToken">Cancels the comparison.</param>
    /// <returns>A task that completes when the table lacks nothing.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="connection"/> is null.</exception>
    /// <exception cref="InvalidOperationException">The table differs, and the message lists every
    /// difference; or the connection has a transaction, is not open, is read-only or lacks
    /// <c>TEMPORARY</c> on the database; or an ambient transaction is current.</exception>
    /// <exception cref="DbException">PostgreSQL refused a statement.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the comparison
    /// completed.</exception>
    public Task VerifyTableAsync(
        DbConnection connection,
        CancellationToken cancellationToken = default
    ) =>
        StorageVerifications.VerifyAsync(
            [PostgresCommandReceiptsTable.Verification(_schema, _table)],
            connection,
            cancellationToken
        );

    /// <inheritdoc />
    protected override async Task LockAsync(
        DbTransaction transaction,
        CommandReceiptKey key,
        CancellationToken cancellationToken
    )
    {
        // Each ReadCommitted statement reads a new snapshot, so the read after the lock sees the
        // previous holder's commit. A transaction snapshot could predate it.
        if (transaction.IsolationLevel != IsolationLevel.ReadCommitted)
            throw new InvalidOperationException(
                "A command receipt requires the caller's open ReadCommitted transaction without an ambient transaction."
            );

        await using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT pg_advisory_xact_lock(@key)";
        var lockKey = command.CreateParameter();
        lockKey.ParameterName = "key";
        lockKey.Value = LockKey(key);
        command.Parameters.Add(lockKey);
        await DriverCallCancellation.RunAsync(command.ExecuteNonQueryAsync, cancellationToken);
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
                _schema,
                _table,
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

    // The base is constructed with the quoted name, so the names are validated here.
    private static string Quote(string schema, string table)
    {
        ValidateIdentifier(schema, nameof(schema));
        ValidateIdentifier(table, nameof(table));

        using var identifiers = new NpgsqlCommandBuilder();
        return identifiers.QuoteIdentifier(schema) + "." + identifiers.QuoteIdentifier(table);
    }

    private static void ValidateIdentifier(string identifier, string paramName)
    {
        ArgumentNullException.ThrowIfNull(identifier, paramName);

        if (
            string.IsNullOrWhiteSpace(identifier)
            || identifier.Contains('\0', StringComparison.Ordinal)
            || Encoding.UTF8.GetByteCount(identifier) > MaxIdentifierBytes
        )
            throw new ArgumentException(
                "Use a nonblank PostgreSQL identifier of at most 63 UTF-8 bytes with no NUL character.",
                paramName
            );
    }
}
