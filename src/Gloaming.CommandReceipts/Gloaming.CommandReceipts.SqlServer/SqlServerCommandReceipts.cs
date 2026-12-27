using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using Gloaming.StorageVerification.StorageAuthoring;

namespace Gloaming.CommandReceipts.SqlServer;

/// <summary>
/// Stores the receipts of logical commands in one SQL Server table, on the caller's transaction.
/// </summary>
/// <remarks>
/// An exclusive application lock owned by that transaction serializes attempts on one key.
/// Acquire requires an active ReadCommitted transaction.
/// </remarks>
public sealed class SqlServerCommandReceipts : CommandReceiptStore
{
    // The longest nvarchar that SQL Server declares with a length; longer text is nvarchar(max).
    private const int MaxSizedTextLength = 4000;

    private readonly string _schema;
    private readonly string _table;

    /// <summary>Binds the store to one table.</summary>
    /// <remarks>
    /// Each name must be nonblank, contain no NUL and have at most 128 characters, SQL Server's
    /// identifier limit.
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

    /// <summary>Gives the table's DDL, for the consumer to copy into a migration it owns.</summary>
    /// <remarks>
    /// The schema must already exist. Binary collation keeps key equality ordinal.
    /// </remarks>
    /// <returns>The <c>CREATE TABLE</c> statement.</returns>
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
    /// <exception cref="ArgumentNullException"><paramref name="connection"/> is null.</exception>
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
            await DriverCallCancellation.RunAsync(command.ExecuteScalarAsync, cancellationToken),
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
            parameter.Size = text.Length <= MaxSizedTextLength ? MaxSizedTextLength : -1;
        }
    }

    // Protocol v1. A resource name is at most 255 characters, hence the hash. Each hashed part ends
    // with NUL, which none of them can contain, so the text names one key. The table is left out:
    // SQL Server resolves one table under several spellings (collation, trailing spaces), which
    // would give it several locks, so a database's receipt tables share one lock space.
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
            || identifier.Length > SqlServerCommandReceiptsTable.MaxIdentifierLength
        )
            throw new ArgumentException(
                "Use a nonblank SQL Server identifier of at most 128 characters with no NUL character.",
                paramName
            );
    }
}
