using System.Data.Common;

namespace Gloaming.CommandReceipts.TestSupport;

/// <summary>What a caller who cancelled receives from a store while a statement waits on the server,
/// whatever its driver reports. SQLite has no server that shows a wait.</summary>
public abstract class ReceiptCancellationBehaviour(ReceiptHarness harness) : IAsyncLifetime
{
    private static readonly CommandReceiptKey Key = new("tenant", "issue", Guid.NewGuid());

    /// <summary>The test's own token.</summary>
    protected static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>Waits until a session waits for another session's lock.</summary>
    protected abstract Task WaitForBlockedSessionAsync(CancellationToken cancellationToken);

    /// <summary>A statement that takes the whole receipt table for its transaction.</summary>
    protected abstract string LockTableSql { get; }

    /// <inheritdoc />
    public async ValueTask InitializeAsync() => await harness.CreateDatabaseAsync(Token);

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return harness.DisposeAsync();
    }

    [Theory]
    [InlineData("acquire")]
    [InlineData("retain")]
    public Task Operation_CancelledWhileItsStatementWaits_ThrowsTheCallersCancellation(
        string operation
    ) => CancelledWhileWaitingAsync(operation);

    /// <summary>Cancels an operation that the server shows waiting: <c>lock</c> for the key's
    /// lock, <c>acquire</c> or <c>retain</c> for the receipt table.</summary>
    protected async Task CancelledWhileWaitingAsync(string operation)
    {
        await using var holder = await harness.OpenAsync(Token);
        await using var held = await harness.BeginAsync(holder, Token);
        if (operation == "lock")
            await harness.Receipts.AcquireAsync(held, Key, "input", Token);
        else
        {
            await using var hold = holder.CreateCommand();
            hold.Transaction = held;
            hold.CommandText = LockTableSql;
            await hold.ExecuteNonQueryAsync(Token);
        }

        await using var connection = await harness.OpenAsync(Token);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var waiting = RunAsync(connection, operation, caller.Token);
        await WaitForBlockedSessionAsync(Token);
        await caller.CancelAsync();

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(caller.Token, cancelled.CancellationToken);
    }

    /// <summary>Acquires, retains or verifies on the connection with the caller's token.</summary>
    protected async Task RunAsync(
        DbConnection connection,
        string operation,
        CancellationToken caller
    )
    {
        if (operation == "verify")
        {
            await harness.VerifyTableAsync(connection, caller);
            return;
        }

        await using var transaction = await harness.BeginAsync(connection, Token);
        if (operation == "retain")
            await harness.Receipts.RetainAsync(transaction, Key, "input", new(1, "result"), caller);
        else
            await harness.Receipts.AcquireAsync(transaction, Key, "input", caller);
    }
}
