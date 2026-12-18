using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;

namespace Gloaming.CommandReceipts.SqlServer;

/// <summary>Logical-command receipts in one SQL Server table, on the caller's transaction. An
/// exclusive application lock owned by that transaction serializes attempts on one key.</summary>
public sealed class SqlServerCommandReceipts
{
    private readonly string quoted;

    /// <summary>Binds the store to one table. Each name must be nonblank, contain no NUL and
    /// have at most 128 characters, SQL Server's identifier limit.</summary>
    public SqlServerCommandReceipts(string schema, string table = "command_receipts")
    {
        ValidateIdentifier(schema, nameof(schema));
        ValidateIdentifier(table, nameof(table));

        quoted = Quote(schema) + "." + Quote(table);
    }

    /// <summary>The table's DDL, for the consumer to copy into a migration it owns. The schema
    /// must already exist. Binary collation keeps key equality ordinal.</summary>
    public string CreateTableSql() => $"""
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
        CommandReceiptRules.ValidateInput(input);

        var connection = Connection(transaction);
        // ReadCommitted reads see the previous holder's commit, with or without
        // READ_COMMITTED_SNAPSHOT. A Snapshot transaction could read from before it.
        if (transaction.IsolationLevel != IsolationLevel.ReadCommitted)
            throw new InvalidOperationException(
                "Acquire a command receipt in a ReadCommitted transaction."
            );

        await using (
            var command = Command(
                connection,
                transaction,
                """
                DECLARE @status int;
                EXEC @status = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction';
                SELECT @status;
                """
            )
        )
        {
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

        await using var read = Command(
            connection,
            transaction,
            $"SELECT format_version, input, result FROM {quoted} WHERE scope_key = @scope AND operation = @operation AND operation_id = @id"
        );
        AddKey(read, key);
        await using var reader = await read.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;

        return CommandReceiptRules.Replay(
            input,
            reader.GetString(1),
            reader.GetInt32(0),
            reader.GetString(2)
        );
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
        CommandReceiptRules.ValidateInput(input);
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

    // SqlClient clears the connection of a completed transaction.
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
