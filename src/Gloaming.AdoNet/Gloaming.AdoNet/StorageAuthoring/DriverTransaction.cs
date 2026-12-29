using System.Data;
using System.Data.Common;

namespace Gloaming.AdoNet.StorageAuthoring;

/// <summary>Checks the transaction that a caller passes to an operation, before its first
/// statement.</summary>
/// <remarks>
/// An ambient <c>System.Transactions</c> transaction is refused beside the caller's own, which is not
/// part of it: the rows would stay when the ambient one rolls back. Npgsql keeps the connection of a
/// completed transaction. <see cref="RequireOpen"/> accepts such a transaction, and the first statement
/// fails instead. <see cref="RequireReadCommitted"/> then throws Npgsql's own
/// <see cref="InvalidOperationException"/>, because Npgsql no longer tells the isolation level.
/// </remarks>
public static class DriverTransaction
{
    /// <summary>Refuses a transaction that has ended, or any while an ambient one is current.</summary>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="operation">What requires the transaction, as the subject of the message's
    /// sentence, such as <c>Inbox intake</c>.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="InvalidOperationException">The transaction has no connection because it ended,
    /// or an ambient transaction is current.</exception>
    public static void RequireOpen(DbTransaction transaction, string operation)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(operation);

        if (!IsOpen(transaction))
            throw new InvalidOperationException(
                $"{operation} requires the caller's open transaction without an ambient transaction."
            );
    }

    /// <summary>Refuses a transaction that has ended or has another isolation level than
    /// <see cref="IsolationLevel.ReadCommitted"/>, or any while an ambient one is current.</summary>
    /// <remarks>A transaction without a connection is refused before its isolation level is read, because
    /// a driver can refuse to tell the level of an ended one.</remarks>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="operation">What requires the transaction, as the subject of the message's
    /// sentence, such as <c>Inbox intake</c>.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="InvalidOperationException">The transaction has no connection because it ended,
    /// its isolation level is another one, or an ambient transaction is current.</exception>
    public static void RequireReadCommitted(DbTransaction transaction, string operation)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(operation);

        if (!IsOpen(transaction) || transaction.IsolationLevel != IsolationLevel.ReadCommitted)
            throw new InvalidOperationException(
                $"{operation} requires the caller's open ReadCommitted transaction without an ambient transaction."
            );
    }

    private static bool IsOpen(DbTransaction transaction) =>
        System.Transactions.Transaction.Current is null && transaction.Connection is not null;
}
