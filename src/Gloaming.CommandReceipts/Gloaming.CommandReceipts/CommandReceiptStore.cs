using System.Data.Common;

namespace Gloaming.CommandReceipts;

/// <summary>Logical-command receipts in one table, on the caller's transaction. The acquire and
/// retain sequence is the same on every database and lives here; each database package derives
/// a sealed store whose protected steps issue that database's statements.</summary>
/// <remarks>Gloaming's database packages derive this class; it is not a supported extension
/// point, and its protected steps may change in any release together with those
/// packages.</remarks>
public abstract class CommandReceiptStore
{
    private readonly int _maxTextBytes;

    /// <summary>Called by a database package's store; see the class remarks.</summary>
    /// <param name="maxTextBytes">The store's budget; see <see cref="DefaultMaxTextBytes"/>.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxTextBytes"/> is not
    /// positive.</exception>
    protected CommandReceiptStore(int maxTextBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTextBytes);

        _maxTextBytes = maxTextBytes;
    }

    /// <summary>The budget of a store that is not given another: 1 MiB (1,048,576 bytes).</summary>
    /// <remarks>A store's budget is the most UTF-8 bytes it accepts of the comparison input and,
    /// separately, of the result payload. Larger text is refused before the lock or the insert;
    /// pass a digest or a reference instead.</remarks>
    public const int DefaultMaxTextBytes = 1024 * 1024;

    /// <summary>The table's DDL, for the consumer to copy into a migration it owns.</summary>
    public abstract string CreateTableSql();

    /// <summary>Takes the store's lock for the key, waiting for any other attempt that holds it,
    /// then compares retained input ordinally and returns the original result, or null when the
    /// caller may decide and retain. The transaction must be active and meet its store's
    /// requirement; the caller owns authorization and commit. A driver exception propagates
    /// unchanged.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="transaction"/>,
    /// <paramref name="key"/> or <paramref name="input"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="input"/> contains NUL, is not
    /// well-formed UTF-16 or exceeds the store's budget; refused before the lock.</exception>
    /// <exception cref="InvalidOperationException">The transaction has ended, or the store
    /// refused the transaction or did not get its lock.</exception>
    /// <exception cref="CommandReceiptConflictException">The key's retained input
    /// differs.</exception>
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

        var connection = Connection(transaction);
        await LockAsync(connection, transaction, key, cancellationToken);

        // The read is a new statement after the lock, so it sees the previous holder's commit.
        await using var read = ReadCommand(connection, transaction, key);
        await using var reader = await read.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;

        // The conflict discloses neither input.
        if (!string.Equals(reader.GetString(1), input, StringComparison.Ordinal))
            throw new CommandReceiptConflictException();

        return new(reader.GetInt32(0), reader.GetString(2));
    }

    /// <summary>Inserts the completed receipt on the transaction that acquired the key. It
    /// commits with the caller's business writes; commit only when every write in the
    /// transaction succeeded. A driver exception, such as a primary-key violation, propagates
    /// unchanged.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="transaction"/>,
    /// <paramref name="key"/>, <paramref name="input"/> or <paramref name="result"/> is
    /// null.</exception>
    /// <exception cref="ArgumentException"><paramref name="input"/> contains NUL or is not
    /// well-formed UTF-16, or it or the payload of <paramref name="result"/> exceeds the store's
    /// budget; refused before the insert.</exception>
    /// <exception cref="InvalidOperationException">The transaction has ended.</exception>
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

        await using var insert = InsertCommand(
            Connection(transaction),
            transaction,
            key,
            input,
            result
        );
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Takes the database's lock for <paramref name="key"/>, owned by
    /// <paramref name="transaction"/> and waiting for any other holder, so that the following
    /// read sees that holder's commit. Where the database can tell that the transaction would
    /// read from before that commit, refuses it first with an
    /// <see cref="InvalidOperationException"/>. Returns once the lock is held.</summary>
    protected abstract Task LockAsync(
        DbConnection connection,
        DbTransaction transaction,
        CommandReceiptKey key,
        CancellationToken cancellationToken
    );

    /// <summary>A command on <paramref name="transaction"/> that reads the receipt retained for
    /// <paramref name="key"/>: no row, or one row of <c>format_version</c> (an integer),
    /// <c>input</c> and <c>result</c>, in that order. The caller disposes it.</summary>
    protected abstract DbCommand ReadCommand(
        DbConnection connection,
        DbTransaction transaction,
        CommandReceiptKey key
    );

    /// <summary>A command on <paramref name="transaction"/> that inserts the completed receipt.
    /// The caller disposes it.</summary>
    protected abstract DbCommand InsertCommand(
        DbConnection connection,
        DbTransaction transaction,
        CommandReceiptKey key,
        string input,
        CommandReceiptContent result
    );

    // Text a store would not keep exactly, or that exceeds the budget, is refused before the lock
    // and the insert, so no refused input is granted execution or stored: a retry with the same
    // input would conflict and a different input could replay.
    private void ValidateInput(string input)
    {
        ArgumentNullException.ThrowIfNull(input);

        CommandReceiptRules.RequireStorable(input, nameof(input));
        CommandReceiptRules.RequireWithin(input, _maxTextBytes, nameof(input));
    }

    // SqlClient and Microsoft.Data.Sqlite clear the connection of a completed transaction; Npgsql
    // keeps it and refuses the transaction's commands itself.
    private static DbConnection Connection(DbTransaction transaction) =>
        transaction.Connection
        ?? throw new InvalidOperationException("The command receipt transaction has ended.");
}
