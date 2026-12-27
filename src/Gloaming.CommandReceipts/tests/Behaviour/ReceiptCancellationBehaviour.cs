using System.Data.Common;

namespace Gloaming.CommandReceipts.Behaviour;

/// <summary>What a caller who cancelled receives from a store while a statement waits for another
/// session's lock, whatever its driver reports.</summary>
public abstract class ReceiptCancellationBehaviour(ReceiptHarness harness) : IAsyncLifetime
{
    private static readonly CommandReceiptKey Key = new("tenant", "issue", Guid.NewGuid());

    /// <summary>The test's own token.</summary>
    protected static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>Runs the operation on the waiter, which another session's lock keeps waiting, and
    /// cancels the caller during that wait. Ends as the operation does.</summary>
    protected abstract Task CancelOnceItWaitsAsync(
        DbConnection waiter,
        Func<Task> operation,
        CancellationTokenSource caller
    );

    /// <summary>A statement that keeps every other session's statement on the receipt table waiting
    /// until its transaction ends.</summary>
    protected abstract string LockTableSql { get; }

    /// <inheritdoc />
    public async ValueTask InitializeAsync() => await harness.CreateDatabaseAsync(Token);

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return harness.DisposeAsync();
    }

    // SqlClient and Microsoft.Data.Sqlite throw a cancellation of their own here, without the
    // caller's token, which the packages add.
    [Theory]
    [InlineData("acquire")]
    [InlineData("retain")]
    [InlineData("verify")]
    public async Task Operation_WithACancelledToken_ThrowsTheCallersCancellation(string operation)
    {
        using var caller = new CancellationTokenSource();
        await caller.CancelAsync();
        await using var connection = await harness.OpenAsync(Token);

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RunAsync(connection, operation, caller.Token)
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
    }

    [Theory]
    [InlineData("acquire")]
    [InlineData("retain")]
    public async Task Operation_CancelledWhileItsStatementWaits_ThrowsTheCallersCancellation(
        string operation
    )
    {
        await using var holder = await harness.OpenAsync(Token);
        await using var held = await harness.BeginAsync(holder, Token);
        await using var hold = holder.CreateCommand();
        hold.Transaction = held;
        hold.CommandText = LockTableSql;
        await hold.ExecuteNonQueryAsync(Token);

        await AssertCancelledWhileWaitingAsync(operation);
    }

    [Fact]
    public async Task Acquire_CancelledWhileItWaitsForTheKeysLock_ThrowsTheCallersCancellationAndTheHolderCommits()
    {
        var result = new CommandReceiptContent(1, "held");
        await using (var holder = await harness.OpenAsync(Token))
        {
            await using var held = await harness.BeginAsync(holder, Token);
            Assert.Null(await harness.Receipts.AcquireAsync(held, Key, "input", Token));

            await AssertCancelledWhileWaitingAsync("acquire");

            await harness.Receipts.RetainAsync(held, Key, "input", result, Token);
            await held.CommitAsync(Token);
        }

        await using var connection = await harness.OpenAsync(Token);
        await using var replay = await harness.BeginAsync(connection, Token);
        Assert.Equal(result, await harness.Receipts.AcquireAsync(replay, Key, "input", Token));
    }

    private async Task AssertCancelledWhileWaitingAsync(string operation)
    {
        await using var connection = await harness.OpenAsync(Token);
        await using var transaction = await harness.BeginAsync(connection, Token);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CancelOnceItWaitsAsync(
                connection,
                () => RunAsync(transaction, operation, caller.Token),
                caller
            )
        );
        Assert.Equal(caller.Token, cancelled.CancellationToken);
    }

    // Acquires, retains or verifies on the connection with the caller's token.
    private async Task RunAsync(DbConnection connection, string operation, CancellationToken caller)
    {
        if (operation == "verify")
        {
            await harness.VerifyTableAsync(connection, caller);
            return;
        }

        await using var transaction = await harness.BeginAsync(connection, Token);
        await RunAsync(transaction, operation, caller);
    }

    /// <summary>Acquires or retains in the transaction with the caller's token.</summary>
    protected Task RunAsync(
        DbTransaction transaction,
        string operation,
        CancellationToken caller
    ) =>
        operation == "retain"
            ? harness.Receipts.RetainAsync(transaction, Key, "input", new(1, "result"), caller)
            : harness.Receipts.AcquireAsync(transaction, Key, "input", caller);
}
