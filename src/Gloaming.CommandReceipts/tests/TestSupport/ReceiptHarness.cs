using System.Data.Common;

namespace Gloaming.CommandReceipts.TestSupport;

/// <summary>What a database suite supplies to the shared receipt behaviour: a fresh database with
/// the receipt table and an <c>effects (id)</c> table, caller transactions and the store, which
/// the behaviour drives through the <see cref="CommandReceiptStore"/> base.</summary>
public abstract class ReceiptHarness
{
    /// <summary>The quoted receipt table.</summary>
    public abstract string ReceiptTable { get; }

    /// <summary>Creates a fresh database with the store's published DDL and the effect table.</summary>
    public abstract Task CreateDatabaseAsync(CancellationToken cancellationToken);

    /// <summary>Opens a new connection to that database.</summary>
    public abstract Task<DbConnection> OpenAsync(CancellationToken cancellationToken);

    /// <summary>Begins a caller transaction in the form that is hardest for the store: deferred
    /// on SQLite, so the store must take the write lock itself.</summary>
    public abstract Task<DbTransaction> BeginAsync(
        DbConnection connection,
        CancellationToken cancellationToken
    );

    /// <summary>The database's store, bound to <see cref="ReceiptTable"/>.</summary>
    public abstract CommandReceiptStore Receipts { get; }

    /// <summary>A store on the same table with its own text budget.</summary>
    public abstract CommandReceiptStore BudgetedReceipts(int maxTextBytes);

    /// <summary>Completes once another connection waits for a receipt lock. SQLite exposes no
    /// lock waits, so its harness waits a fixed time instead, and the SQLite suite adds a
    /// deterministic contention case.</summary>
    public abstract Task WaitForLockWaiterAsync(CancellationToken cancellationToken);

    /// <summary>Removes the database, if the harness created one outside the container.</summary>
    public virtual ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
