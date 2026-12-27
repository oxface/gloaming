using System.Data.Common;

namespace Gloaming.CommandReceipts.Behaviour;

/// <summary>The shared cancellations on a server, which shows from another session that a statement
/// waits.</summary>
public abstract class ServerReceiptCancellationBehaviour(ReceiptHarness harness)
    : ReceiptCancellationBehaviour(harness)
{
    /// <summary>Waits until a session waits for another session's lock.</summary>
    protected abstract Task WaitForBlockedSessionAsync(CancellationToken cancellationToken);

    /// <inheritdoc />
    protected sealed override async Task CancelOnceItWaitsAsync(
        DbConnection waiter,
        Func<Task> operation,
        CancellationTokenSource caller
    )
    {
        var waiting = operation();
        await WaitForBlockedSessionAsync(Token);
        await caller.CancelAsync();
        await waiting;
    }
}
