using System.Data.Common;

namespace Gloaming.CommandReceipts;

/// <summary>
/// Stores and reads the receipts of logical commands in one table, on the caller's transaction.
/// </summary>
/// <remarks>
/// <para>
/// The acquire and retain sequence and its read and insert statements are the same on every
/// database and live here. Each database package derives a sealed store that supplies what
/// differs: the quoted table, its DDL, the lock and how a parameter value is bound.
/// </para>
/// <para>
/// Gloaming's database packages derive this class. It is not a supported extension point, and its
/// protected members may change in any release together with those packages.
/// </para>
/// </remarks>
public abstract class CommandReceiptStore
{
    private const string TransactionRefusal =
        "A command receipt requires the caller's open transaction without an ambient transaction.";

    private readonly int _maxTextBytes;

    /// <summary>Creates a database package's store; see the class remarks.</summary>
    /// <param name="quotedTable">
    /// The store's table, schema-qualified and quoted for its database. It is written into the
    /// statements as given, so the store validates and quotes the names. The table has the columns
    /// <c>scope_key</c>, <c>operation</c>, <c>operation_id</c>, <c>format_version</c>, <c>input</c>
    /// and <c>result</c>.
    /// </param>
    /// <param name="maxTextBytes">
    /// The store's budget; see <see cref="DefaultMaxTextBytes"/>.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="maxTextBytes"/> is not positive.
    /// </exception>
    protected CommandReceiptStore(string quotedTable, int maxTextBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTextBytes);

        QuotedTable = quotedTable;
        _maxTextBytes = maxTextBytes;
    }

    /// <summary>The budget of a store that is not given another: 1 MiB (1,048,576 bytes).</summary>
    /// <remarks>
    /// A store's budget is the most UTF-8 bytes it accepts of the comparison input and, separately,
    /// of the result payload. Larger text is refused before the lock or the insert; pass a digest
    /// or a reference instead.
    /// </remarks>
    public const int DefaultMaxTextBytes = 1024 * 1024;

    /// <summary>
    /// The table as the store's statements name it, as the constructor received it.
    /// </summary>
    protected string QuotedTable { get; }

    /// <summary>Gives the table's DDL, for the consumer to copy into a migration it owns.</summary>
    /// <returns>The <c>CREATE TABLE</c> statement.</returns>
    public abstract string CreateTableSql();

    /// <summary>
    /// Takes the lock of a key and returns the result already stored under it, or null when the
    /// caller may decide and retain.
    /// </summary>
    /// <remarks>
    /// The call waits for any other attempt that holds the key's lock, then compares the stored
    /// comparison input with <paramref name="input"/> ordinally. The transaction must be active and
    /// meet its store's requirement; the caller owns authorization and commit. Unless the token was
    /// cancelled, a driver exception propagates unchanged.
    /// </remarks>
    /// <param name="transaction">The caller's open transaction, which then holds the lock.</param>
    /// <param name="key">The action's key.</param>
    /// <param name="input">
    /// The consumer's text that an equal retry repeats exactly, such as the command's content or a
    /// digest of it.
    /// </param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The stored result of the action, or null when the key has no receipt.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="transaction"/>, <paramref name="key"/> or <paramref name="input"/> is null.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="input"/> contains NUL, is not well-formed UTF-16 or exceeds the store's
    /// budget; refused before the lock.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// An ambient <c>System.Transactions</c> transaction is current, the transaction has ended, or
    /// the store refused the transaction or did not get its lock.
    /// </exception>
    /// <exception cref="CommandReceiptConflictException">
    /// The key's stored input differs.
    /// </exception>
    /// <exception cref="InvalidDataException">
    /// The key's stored format version is below 1 or too large for an <c>int</c>, or its result, as
    /// the driver reads it, holds NUL or an unpaired surrogate. Only SQL from elsewhere stores such
    /// a value. The inner exception can quote the stored format version, never the result.
    /// </exception>
    /// <exception cref="DbException">The database or its driver failed.</exception>
    /// <exception cref="OperationCanceledException">
    /// The token was cancelled before the operation completed; the driver's exception, if it threw
    /// one, is the inner exception. No receipt has been written. SQLite doesn't interrupt a wait
    /// for a lock: there the call ends only when the lock is released or the command timeout
    /// passes.
    /// </exception>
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
        RequireTransaction(transaction);
        await LockAsync(transaction, key, cancellationToken);

        // The read is a new statement after the lock, so it sees the previous holder's commit.
        await using var read = ReadCommand(transaction, key);
        var receipts = await DriverRows.ReadAsync(
            read,
            reader => Replay(reader, key, input),
            cancellationToken
        );
        return receipts.FirstOrDefault();
    }

    private static CommandReceiptContent Replay(
        DbDataReader reader,
        CommandReceiptKey key,
        string input
    )
    {
        // The conflict discloses neither input.
        if (!string.Equals(reader.GetString(1), input, StringComparison.Ordinal))
            throw new CommandReceiptConflictException(key);

        // A version too large for an int, or a value the constructor refuses, is a bad stored row and
        // not a bad argument of this call.
        try
        {
            return new(reader.GetInt32(0), reader.GetString(2));
        }
        catch (Exception error) when (error is ArgumentException or OverflowException)
        {
            throw new InvalidDataException("The retained command receipt is invalid.", error);
        }
    }

    /// <summary>Inserts the receipt of a key on the transaction that acquired it.</summary>
    /// <remarks>
    /// The receipt commits with the caller's business writes; commit only when every write in the
    /// transaction succeeded. Unless the token was cancelled, a driver exception, such as a
    /// primary-key violation, propagates unchanged.
    /// </remarks>
    /// <param name="transaction">The transaction passed to <see cref="AcquireAsync"/>.</param>
    /// <param name="key">The action's key.</param>
    /// <param name="input">The comparison input passed to <see cref="AcquireAsync"/>.</param>
    /// <param name="result">The result that a later equal attempt receives.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that completes when the receipt is inserted, not yet committed.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="transaction"/>, <paramref name="key"/>, <paramref name="input"/> or
    /// <paramref name="result"/> is null.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="input"/> contains NUL or is not well-formed UTF-16, or it or the payload of
    /// <paramref name="result"/> exceeds the store's budget; refused before the insert.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// An ambient <c>System.Transactions</c> transaction is current, or the transaction has ended.
    /// </exception>
    /// <exception cref="DbException">The database refused the insert.</exception>
    /// <exception cref="OperationCanceledException">
    /// The token was cancelled before the operation completed; the driver's exception, if it threw
    /// one, is the inner exception. Roll the transaction back. SQLite doesn't interrupt a wait for
    /// a lock: there this exception comes only when the lock is released or the command timeout
    /// passes, and the call has then written nothing. A call that gets the lock can also complete
    /// normally.
    /// </exception>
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
        RequireTransaction(transaction);

        await using var insert = InsertCommand(transaction, key, input, result);
        await DriverCallCancellation.RunAsync(insert.ExecuteNonQueryAsync, cancellationToken);
    }

    /// <summary>
    /// Takes the database's lock for a key, owned by the caller's transaction.
    /// </summary>
    /// <remarks>
    /// The call waits for any other holder, so that the following read sees that holder's commit.
    /// Where the database can tell that the transaction would read from before that commit, the
    /// implementation refuses the transaction first.
    /// </remarks>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="key">The key whose attempts the lock serializes.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>A task that completes once the lock is held.</returns>
    /// <exception cref="InvalidOperationException">
    /// The transaction is refused, or the database did not grant the lock.
    /// </exception>
    /// <exception cref="DbException">The database or its driver failed.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    protected abstract Task LockAsync(
        DbTransaction transaction,
        CommandReceiptKey key,
        CancellationToken cancellationToken
    );

    /// <summary>Sets the value of a parameter of the read or the insert.</summary>
    /// <remarks>
    /// A store overrides it where its database takes a value in another form or needs the parameter
    /// typed.
    /// </remarks>
    /// <param name="parameter">A new, named parameter of the command.</param>
    /// <param name="value">
    /// A key's scope or operation (<see cref="string"/>) or operation ID (<see cref="Guid"/>), a
    /// format version (<see cref="int"/>), or comparison input or a result payload
    /// (<see cref="string"/>).
    /// </param>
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
    private static void RequireTransaction(DbTransaction transaction)
    {
        if (System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException(TransactionRefusal);

        _ = Connection(transaction);
    }

    // SqlClient and Microsoft.Data.Sqlite clear the connection of a completed transaction; Npgsql
    // keeps it and refuses the transaction's commands itself.
    private static DbConnection Connection(DbTransaction transaction) =>
        transaction.Connection ?? throw new InvalidOperationException(TransactionRefusal);
}
