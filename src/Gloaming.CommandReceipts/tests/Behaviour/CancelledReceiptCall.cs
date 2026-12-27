using System.Data.Common;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.CommandReceipts.Behaviour;

// What a store call throws when a driver call it makes ends with a failure, on a connection without a
// server.
internal static class CancelledReceiptCall
{
    internal static readonly CommandReceiptKey Key = new("tenant", "issue", Guid.NewGuid());

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // The caller cancelled during the call: the caller's cancellation, with what the driver reported
    // inside.
    internal static async Task AssertCancellationAsync(
        CancelledDriver driver,
        DriverCall at,
        string report,
        Func<DbTransaction, CancellationToken, Task> operation
    )
    {
        var failure = driver.Create(report);
        using var caller = new CancellationTokenSource();
        await using var connection = new CancelledConnection(caller, at, failure, driver);
        await using var transaction = await connection.BeginTransactionAsync(Token);

        var cancelled = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            operation(transaction, caller.Token)
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.Same(failure, cancelled.InnerException);
    }

    // Nobody cancelled. A lock timeout or a missing right is a DbException too, and the caller must see
    // it.
    internal static async Task AssertFailureAsync(
        CancelledDriver driver,
        DriverCall at,
        Func<DbTransaction, CancellationToken, Task> operation
    )
    {
        var failure = driver.Create("failed command");
        await using var connection = new CancelledConnection(caller: null, at, failure, driver);
        await using var transaction = await connection.BeginTransactionAsync(Token);

        var thrown = await Record.ExceptionAsync(() => operation(transaction, Token));

        Assert.Same(failure, thrown);
    }
}
