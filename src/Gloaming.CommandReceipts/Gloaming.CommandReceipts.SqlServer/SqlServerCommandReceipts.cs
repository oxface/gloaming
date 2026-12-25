using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using Gloaming.StorageVerification.StorageAuthoring;

namespace Gloaming.CommandReceipts.SqlServer;

/// <summary>Logical-command receipts in one SQL Server table, on the caller's transaction. An
/// exclusive application lock owned by that transaction serializes attempts on one key. Acquire
/// requires an active ReadCommitted transaction.</summary>
public sealed class SqlServerCommandReceipts : CommandReceiptStore
{
    private readonly string _schema;
    private readonly string _table;

    /// <summary>Binds the store to one table. Each name must be nonblank, contain no NUL and
    /// have at most 128 characters, SQL Server's identifier limit.</summary>
    /// <param name="schema">The table's schema.</param>
    /// <param name="table">The table's name.</param>
    /// <param name="maxTextBytes">The most UTF-8 bytes the store accepts of the comparison input
    /// and, separately, of the result payload.</param>
    /// <exception cref="ArgumentException">A name breaks the rule above.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxTextBytes"/> is not
    /// positive.</exception>
    public SqlServerCommandReceipts(
        string schema,
        string table = "command_receipts",
        int maxTextBytes = DefaultMaxTextBytes
    )
        : base(Quote(schema, table), maxTextBytes)
    {
        _schema = schema;
        _table = table;
    }

    /// <summary>The table's DDL, for the consumer to copy into a migration it owns. The schema
    /// must already exist. Binary collation keeps key equality ordinal.</summary>
    public override string CreateTableSql() => $"""
        CREATE TABLE {QuotedTable} (
            scope_key nvarchar(256) COLLATE Latin1_General_100_BIN2 NOT NULL,
            operation nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
            operation_id uniqueidentifier NOT NULL,
            format_version int NOT NULL,
            input nvarchar(max) NOT NULL,
            result nvarchar(max) NOT NULL,
            {PrimaryKeyName}PRIMARY KEY (scope_key, operation, operation_id),
            {FormatVersionCheckName}CHECK (format_version > 0)
        );
        """;

    // Each is the clause that names a constraint, or nothing for a temporary table.
    private string PrimaryKeyName => SqlServerCommandReceiptsTable.Constraint("pk_", _table);

    private string FormatVersionCheckName =>
        SqlServerCommandReceiptsTable.Constraint("ck_", _table, "_format_version");

    /// <summary>Verifies that the live table has everything the DDL of
    /// <see cref="CreateTableSql"/> gives it, and changes nothing.</summary>
    /// <param name="connection">An open connection with no transaction on it, neither one begun
    /// through the driver nor one begun with SQL text.</param>
    /// <param name="cancellationToken">Cancels the comparison.</param>
    /// <returns>A task that completes when the table lacks nothing.</returns>
    /// <exception cref="InvalidOperationException">The table differs, and the message lists every
    /// difference; or the connection has a transaction or is not open; or the login lacks
    /// <c>VIEW DEFINITION</c> on the table; or an ambient transaction is current.</exception>
    /// <exception cref="DbException">SQL Server refused a statement.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the comparison
    /// completed.</exception>
    public Task VerifyTableAsync(
        DbConnection connection,
        CancellationToken cancellationToken = default
    ) =>
        StorageVerifications.VerifyAsync(
            [SqlServerCommandReceiptsTable.Verification(_schema, _table)],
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
        // ReadCommitted reads see the previous holder's commit, with or without
        // READ_COMMITTED_SNAPSHOT. A Snapshot transaction could read from before it.
        if (transaction.IsolationLevel != IsolationLevel.ReadCommitted)
            throw new InvalidOperationException(
                "A command receipt requires the caller's open ReadCommitted transaction without an ambient transaction."
            );

        await using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DECLARE @status int;
            EXEC @status = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction';
            SELECT @status;
            """;
        var resource = command.CreateParameter();
        resource.ParameterName = "resource";
        SetParameterValue(resource, Resource(key));
        command.Parameters.Add(resource);
        int status = Convert.ToInt32(
            await DatabaseCancellation.RunAsync(command.ExecuteScalarAsync, cancellationToken),
            System.Globalization.CultureInfo.InvariantCulture
        );
        if (status < 0)
            throw new InvalidOperationException(
                $"SQL Server did not grant the command receipt lock (sp_getapplock returned {status})."
            );
    }

    // Text is declared nvarchar(4000), or nvarchar(max) past 4,000 UTF-16 code units, never the
    // value's own length, so a statement doesn't compile a cached plan per combination of lengths.
    /// <inheritdoc />
    protected override void SetParameterValue(DbParameter parameter, object value)
    {
        parameter.Value = value;
        if (value is string text)
        {
            parameter.DbType = DbType.String;
            parameter.Size = text.Length <= 4000 ? 4000 : -1;
        }
    }

    // Protocol v1: a resource name is at most 255 characters, so the lock names the uppercase
    // hex SHA-256 of the prefix, scope, operation and lowercase D GUID, each followed by NUL;
    // none of them can contain NUL. Application locks belong to the connection's database. The
    // name leaves out the table: SQL Server resolves table names through the database's
    // collation and ignores trailing spaces, so hashing a spelling would give one table several
    // locks. Receipt tables in one database therefore share one lock space.
    private static string Resource(CommandReceiptKey key) =>
        "Gloaming.CommandReceipts/v1/"
        + Convert.ToHexString(
            SHA256.HashData(
                Encoding.UTF8.GetBytes(
                    $"Gloaming.CommandReceipts/SqlServer/v1\0{key.ScopeKey}\0{key.Operation}\0{key.OperationId:D}\0"
                )
            )
        );

    // The base is constructed with the quoted name, so the names are validated here.
    private static string Quote(string schema, string table)
    {
        ValidateIdentifier(schema, nameof(schema));
        ValidateIdentifier(table, nameof(table));

        return Quote(schema) + "." + Quote(table);
    }

    private static string Quote(string identifier) =>
        "[" + identifier.Replace("]", "]]", StringComparison.Ordinal) + "]";

    private static void ValidateIdentifier(string identifier, string paramName)
    {
        ArgumentNullException.ThrowIfNull(identifier, paramName);

        if (
            string.IsNullOrWhiteSpace(identifier)
            || identifier.Contains('\0', StringComparison.Ordinal)
            || identifier.Length > 128
        )
            throw new ArgumentException(
                "Use a nonblank SQL Server identifier of at most 128 characters with no NUL character.",
                paramName
            );
    }
}
