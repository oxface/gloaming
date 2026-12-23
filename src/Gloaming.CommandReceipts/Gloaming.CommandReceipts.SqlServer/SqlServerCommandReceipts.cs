using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;

namespace Gloaming.CommandReceipts.SqlServer;

/// <summary>Logical-command receipts in one SQL Server table, on the caller's transaction. An
/// exclusive application lock owned by that transaction serializes attempts on one key. Acquire
/// requires an active ReadCommitted transaction.</summary>
public sealed class SqlServerCommandReceipts : CommandReceiptStore
{
    private readonly string quoted;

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
        : base(maxTextBytes)
    {
        ValidateIdentifier(schema, nameof(schema));
        ValidateIdentifier(table, nameof(table));

        quoted = Quote(schema) + "." + Quote(table);
    }

    /// <summary>The table's DDL, for the consumer to copy into a migration it owns. The schema
    /// must already exist. Binary collation keeps key equality ordinal.</summary>
    public override string CreateTableSql() => $"""
        CREATE TABLE {quoted} (
            scope_key nvarchar(256) COLLATE Latin1_General_100_BIN2 NOT NULL,
            operation nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
            operation_id uniqueidentifier NOT NULL,
            format_version int NOT NULL CHECK (format_version > 0),
            input nvarchar(max) NOT NULL,
            result nvarchar(max) NOT NULL,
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
        // ReadCommitted reads see the previous holder's commit, with or without
        // READ_COMMITTED_SNAPSHOT. A Snapshot transaction could read from before it.
        if (transaction.IsolationLevel != IsolationLevel.ReadCommitted)
            throw new InvalidOperationException(
                "Acquire a command receipt in a ReadCommitted transaction."
            );

        await using var command = Command(
            connection,
            transaction,
            """
            DECLARE @status int;
            EXEC @status = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction';
            SELECT @status;
            """
        );
        Add(command, "resource", Resource(key));
        int status = Convert.ToInt32(
            await command.ExecuteScalarAsync(cancellationToken),
            System.Globalization.CultureInfo.InvariantCulture
        );
        if (status < 0)
            throw new InvalidOperationException(
                $"SQL Server did not grant the command receipt lock (sp_getapplock returned {status})."
            );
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

    // Text is declared nvarchar(4000), or nvarchar(max) past 4,000 UTF-16 code units, never the
    // value's own length, so a statement doesn't compile a cached plan per combination of lengths.
    private static void Add(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        if (value is string text)
        {
            parameter.DbType = DbType.String;
            parameter.Size = text.Length <= 4000 ? 4000 : -1;
        }

        command.Parameters.Add(parameter);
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
