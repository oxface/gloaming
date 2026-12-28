using System.Data.Common;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.CommandReceipts.Behaviour;

/// <summary>The shared cancellations on a server, which shows from another session that a statement
/// waits.</summary>
public abstract class ServerReceiptCancellationBehaviour(ReceiptHarness harness)
    : ReceiptCancellationBehaviour(harness)
{
    private readonly ReceiptHarness _receipts = harness;

    /// <summary>Waits until a session waits for another session's lock.</summary>
    protected abstract Task WaitForBlockedSessionAsync(CancellationToken cancellationToken);

    /// <summary>A statement that keeps the verification of the receipt table waiting until its
    /// transaction ends.</summary>
    protected abstract string HoldVerificationSql { get; }

    [Fact]
    public async Task Verify_CancelledWhileItsStatementWaits_ThrowsTheCallersCancellation()
    {
        await using var holder = await _receipts.OpenAsync(Token);
        await using var held = await _receipts.BeginAsync(holder, Token);
        await using var hold = holder.CreateCommand();
        hold.Transaction = held;
        hold.CommandText = HoldVerificationSql;
        await hold.ExecuteNonQueryAsync(Token);
        // A verification takes a connection without a transaction.
        await using var connection = await _receipts.OpenAsync(Token);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CancelOnceItWaitsAsync(
                connection,
                () => _receipts.VerifyTableAsync(connection, caller.Token),
                caller
            )
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
    }

    /// <inheritdoc />
    protected sealed override async Task CancelOnceItWaitsAsync(
        DbConnection waiter,
        Func<Task> operation,
        CancellationTokenSource caller
    )
    {
        var waiting = operation();
        await WaitForBlockedSessionAsync(Token);
        await CancelledWait.CancelAsync(waiting, caller);
    }
}
