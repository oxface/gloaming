using System.Data.Common;
using System.Globalization;
using Gloaming.StorageVerification.StorageAuthoring;

namespace Gloaming.CommandReceipts.Sqlite;

/// <summary>Logical-command receipts in one SQLite table, on the caller's transaction. The
/// database write lock, taken by the first statement, serializes every attempt. The transaction
/// passed to acquire must be active and must not have read before the call unless it already
/// holds the write lock.</summary>
public sealed class SqliteCommandReceipts : CommandReceiptStore
{
    private readonly string _schema;
    private readonly string _table;

    /// <summary>Binds the store to one table of a database (<c>main</c> or an attached
    /// database). Each name must be nonblank and contain no NUL.</summary>
    /// <param name="schema">The database's name.</param>
    /// <param name="table">The table's name.</param>
    /// <param name="maxTextBytes">The most UTF-8 bytes the store accepts of the comparison input
    /// and, separately, of the result payload.</param>
    /// <exception cref="ArgumentException">A name breaks the rule above.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxTextBytes"/> is not
    /// positive.</exception>
    public SqliteCommandReceipts(
        string schema,
        string table = "command_receipts",
        int maxTextBytes = DefaultMaxTextBytes
    )
        : base(Quote(schema, table), maxTextBytes)
    {
        _schema = schema;
        _table = table;
    }

    /// <summary>The table's DDL, for the consumer to copy into a migration it owns. The
    /// operation ID is lowercase <c>D</c> text.</summary>
    public override string CreateTableSql() => $"""
        CREATE TABLE {QuotedTable} (
            scope_key TEXT NOT NULL,
            operation TEXT NOT NULL,
            operation_id TEXT NOT NULL,
            format_version INTEGER NOT NULL CHECK (format_version > 0),
            input TEXT NOT NULL,
            result TEXT NOT NULL,
            PRIMARY KEY (scope_key, operation, operation_id)
        ) STRICT;
        """;

    /// <summary>Verifies that the live table has everything the DDL of
    /// <see cref="CreateTableSql"/> gives it, and changes nothing.</summary>
    /// <param name="connection">An open connection with no transaction on it, neither one begun
    /// through the driver nor one begun with SQL text.</param>
    /// <param name="cancellationToken">Cancels the comparison.</param>
    /// <returns>A task that completes when the table lacks nothing.</returns>
    /// <exception cref="InvalidOperationException">The table differs, and the message lists every
    /// difference; or the connection has a transaction or is not open; or an ambient transaction
    /// is current.</exception>
    /// <exception cref="DbException">SQLite refused a statement.</exception>
    public Task VerifyTableAsync(
        DbConnection connection,
        CancellationToken cancellationToken = default
    ) =>
        StorageVerifications.VerifyAsync(
            [SqliteCommandReceiptsTable.Verification(_schema, _table)],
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
        // A deferred transaction takes the write lock here, before it reads, so the read sees
        // the previous writer's commit. Without the lock it could read and then fail to upgrade.
        await using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"UPDATE {QuotedTable} SET scope_key = scope_key WHERE 0";
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // The ID is bound as text the package chooses, not in the driver's GUID format.
    /// <inheritdoc />
    protected override void SetParameterValue(DbParameter parameter, object value) =>
        parameter.Value = value is Guid id ? id.ToString("D", CultureInfo.InvariantCulture) : value;

    // The base is constructed with the quoted name, so the names are validated here.
    private static string Quote(string schema, string table)
    {
        ValidateIdentifier(schema, nameof(schema));
        ValidateIdentifier(table, nameof(table));

        return Quote(schema) + "." + Quote(table);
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
