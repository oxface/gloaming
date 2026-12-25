using System.Data.Common;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;

namespace Gloaming.EntityFrameworkCore.Tests;

// What the helper leaves as it is. The exceptions that it translates are SqlClient's, so the SQL Server
// suite constructs them.
public sealed class CallerCancellationTests
{
    [Fact]
    public async Task DatabaseFailure_WithoutACancellation_IsThrownUnchanged()
    {
        using var caller = new CancellationTokenSource();
        var failure = new DatabaseFailure();

        var thrown = await Record.ExceptionAsync(() => FailAsync(failure, caller.Token));

        Assert.Same(failure, thrown);
    }

    [Fact]
    public async Task ArgumentException_AfterTheCallerCancelled_IsThrownUnchanged()
    {
        using var caller = new CancellationTokenSource();
        await caller.CancelAsync();
        var failure = new ArgumentException("refused");

        var thrown = await Record.ExceptionAsync(() => FailAsync(failure, caller.Token));

        Assert.Same(failure, thrown);
    }

    [Fact]
    public async Task Cancellation_WithTheCallersToken_IsThrownUnchanged()
    {
        using var caller = new CancellationTokenSource();
        await caller.CancelAsync();
        var failure = new OperationCanceledException(caller.Token);

        var thrown = await Record.ExceptionAsync(() => FailAsync(failure, caller.Token));

        Assert.Same(failure, thrown);
    }

    [Fact]
    public async Task Result_OfACallCompletedBeforeTheCancellation_IsReturned()
    {
        using var caller = new CancellationTokenSource();
        var call = Task.FromResult(7);
        await caller.CancelAsync();

        Assert.Equal(7, await CallerCancellation.AwaitAndTranslateAsync(call, caller.Token));
    }

    private static Task<int> FailAsync(Exception failure, CancellationToken caller) =>
        CallerCancellation.AwaitAndTranslateAsync(Task.FromException<int>(failure), caller);

    private sealed class DatabaseFailure() : DbException("deadlock");
}
