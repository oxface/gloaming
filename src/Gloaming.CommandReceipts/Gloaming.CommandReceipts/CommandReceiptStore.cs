using System.Data.Common;

namespace Gloaming.CommandReceipts;

/// <summary>Logical-command receipts in one table, on the caller's transaction. The acquire and
/// retain sequence and its read and insert statements are the same on every database and live
/// here; each database package derives a sealed store that supplies what differs: the quoted
/// table, its DDL, the lock and how a parameter value is bound.</summary>
/// <remarks>Gloaming's database packages derive this class; it is not a supported extension
/// point, and its protected members may change in any release together with those
/// packages.</remarks>
public abstract class CommandReceiptStore
{
    private readonly int _maxTextBytes;

    /// <summary>Called by a database package's store; see the class remarks.</summary>
    /// <param name="quotedTable">The store's table, schema-qualified and quoted for its
    /// database. It is written into the statements as given, so the store validates and quotes
    /// the names. The table has the columns <c>scope_key</c>, <c>operation</c>,
    /// <c>operation_id</c>, <c>format_version</c>, <c>input</c> and <c>result</c>.</param>
    /// <param name="maxTextBytes">The store's budget; see <see cref="DefaultMaxTextBytes"/>.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxTextBytes"/> is not
    /// positive.</exception>
    protected CommandReceiptStore(string quotedTable, int maxTextBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTextBytes);

        QuotedTable = quotedTable;
        _maxTextBytes = maxTextBytes;
    }

    /// <summary>The budget of a store that is not given another: 1 MiB (1,048,576 bytes).</summary>
    /// <remarks>A store's budget is the most UTF-8 bytes it accepts of the comparison input and,
    /// separately, of the result payload. Larger text is refused before the lock or the insert;
    /// pass a digest or a reference instead.</remarks>
    public const int DefaultMaxTextBytes = 1024 * 1024;

    /// <summary>The table as the store's statements name it, as the constructor received
    /// it.</summary>
    protected string QuotedTable { get; }

    /// <summary>The table's DDL, for the consumer to copy into a migration it owns.</summary>
    public abstract string CreateTableSql();

    /// <summary>Takes the store's lock for the key, waiting for any other attempt that holds it,
    /// then compares retained input ordinally and returns the original result, or null when the
    /// caller may decide and retain. The transaction must be active and meet its store's
    /// requirement; the caller owns authorization and commit. Unless the token was cancelled, a
    /// driver exception propagates unchanged.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="transaction"/>,
    /// <paramref name="key"/> or <paramref name="input"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="input"/> contains NUL, is not
    /// well-formed UTF-16 or exceeds the store's budget; refused before the lock.</exception>
    /// <exception cref="InvalidOperationException">An ambient <c>System.Transactions</c>
    /// transaction is current, the transaction has ended, or the store refused the transaction or
    /// did not get its lock.</exception>
    /// <exception cref="CommandReceiptConflictException">The key's retained input
    /// differs.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed. SQLite can't interrupt a wait for its write lock, which ends with the driver's
    /// exception instead.</exception>
    public async Task<CommandReceiptContent?> AcquireAsync(
        DbTransaction transaction,
        CommandReceiptKey key,
        string input,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(key);
        ValidateInput(input);
        RequireNoAmbientTransaction();

        // SqlClient and Microsoft.Data.Sqlite clear the connection of an ended transaction.
        // Refuse it before the lock step, which uses the connection.
        _ = Connection(transaction);
        await LockAsync(transaction, key, cancellationToken);

        // The read is a new statement after the lock, so it sees the previous holder's commit.
        await using var read = ReadCommand(transaction, key);
        await using var reader = await DatabaseCancellation.RunAsync(
            read.ExecuteReaderAsync,
            cancellationToken
        );
        if (!await DatabaseCancellation.RunAsync(reader.ReadAsync, cancellationToken))
            return null;

        // The conflict discloses neither input.
        if (!string.Equals(reader.GetString(1), input, StringComparison.Ordinal))
            throw new CommandReceiptConflictException(key);

        return new(reader.GetInt32(0), reader.GetString(2));
    }

    /// <summary>Inserts the completed receipt on the transaction that acquired the key. It
    /// commits with the caller's business writes; commit only when every write in the
    /// transaction succeeded. Unless the token was cancelled, a driver exception, such as a
    /// primary-key violation, propagates unchanged.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="transaction"/>,
    /// <paramref name="key"/>, <paramref name="input"/> or <paramref name="result"/> is
    /// null.</exception>
    /// <exception cref="ArgumentException"><paramref name="input"/> contains NUL or is not
    /// well-formed UTF-16, or it or the payload of <paramref name="result"/> exceeds the store's
    /// budget; refused before the insert.</exception>
    /// <exception cref="InvalidOperationException">An ambient <c>System.Transactions</c>
    /// transaction is current, or the transaction has ended.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed; the driver's exception, if it threw one, is the inner exception.</exception>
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
        ValidateInput(input);
        ArgumentNullException.ThrowIfNull(result);
        CommandReceiptRules.RequireWithin(result.Payload, _maxTextBytes, nameof(result));
        RequireNoAmbientTransaction();

        await using var insert = InsertCommand(transaction, key, input, result);
        await DatabaseCancellation.RunAsync(insert.ExecuteNonQueryAsync, cancellationToken);
    }

    /// <summary>Takes the database's lock for <paramref name="key"/>, owned by
    /// <paramref name="transaction"/> and waiting for any other holder, so that the following
    /// read sees that holder's commit. Where the database can tell that the transaction would
    /// read from before that commit, refuses it first with an
    /// <see cref="InvalidOperationException"/>. Returns once the lock is held.</summary>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="key">The key whose attempts the lock serializes.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    protected abstract Task LockAsync(
        DbTransaction transaction,
        CommandReceiptKey key,
        CancellationToken cancellationToken
    );

    /// <summary>Sets the value of a parameter of the read or the insert. A store overrides it
    /// where its database takes a value in another form or needs the parameter typed.</summary>
    /// <param name="parameter">A new, named parameter of the command.</param>
    /// <param name="value">A key's scope or operation (<see cref="string"/>) or operation ID
    /// (<see cref="Guid"/>), a format version (<see cref="int"/>), or comparison input or a
    /// result payload (<see cref="string"/>).</param>
    protected virtual void SetParameterValue(DbParameter parameter, object value) =>
        parameter.Value = value;

    private DbCommand ReadCommand(DbTransaction transaction, CommandReceiptKey key)
    {
        var read = Command(
            transaction,
            $"SELECT format_version, input, result FROM {QuotedTable} WHERE scope_key = @scope AND operation = @operation AND operation_id = @id"
        );
        AddKey(read, key);
        return read;
    }

    private DbCommand InsertCommand(
        DbTransaction transaction,
        CommandReceiptKey key,
        string input,
        CommandReceiptContent result
    )
    {
        var insert = Command(
            transaction,
            $"INSERT INTO {QuotedTable} (scope_key, operation, operation_id, format_version, input, result) VALUES (@scope, @operation, @id, @version, @input, @result)"
        );
        AddKey(insert, key);
        Add(insert, "version", result.FormatVersion);
        Add(insert, "input", input);
        Add(insert, "result", result.Payload);
        return insert;
    }

    private static DbCommand Command(DbTransaction transaction, string sql)
    {
        var command = Connection(transaction).CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }

    private void AddKey(DbCommand command, CommandReceiptKey key)
    {
        Add(command, "scope", key.ScopeKey);
        Add(command, "operation", key.Operation);
        Add(command, "id", key.OperationId);
    }

    private void Add(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        SetParameterValue(parameter, value);
        command.Parameters.Add(parameter);
    }

    // Text a store would not keep exactly, or that exceeds the budget, is refused before the lock
    // and the insert, so no refused input is granted execution or stored: a retry with the same
    // input would conflict and a different input could replay.
    private void ValidateInput(string input)
    {
        ArgumentNullException.ThrowIfNull(input);

        CommandReceiptRules.RequireStorable(input, nameof(input));
        CommandReceiptRules.RequireWithin(input, _maxTextBytes, nameof(input));
    }

    // The caller's transaction isn't part of an ambient one: after the ambient transaction rolled
    // back, the receipt would stay, and a retry would replay a result whose other writes are gone.
    private static void RequireNoAmbientTransaction()
    {
        if (System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException(
                "A command receipt requires the caller's open transaction without an ambient transaction."
            );
    }

    // SqlClient and Microsoft.Data.Sqlite clear the connection of a completed transaction; Npgsql
    // keeps it and refuses the transaction's commands itself.
    private static DbConnection Connection(DbTransaction transaction) =>
        transaction.Connection
        ?? throw new InvalidOperationException("The command receipt transaction has ended.");
}
