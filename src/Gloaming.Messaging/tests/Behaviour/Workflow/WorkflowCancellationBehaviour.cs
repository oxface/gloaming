using System.Data.Common;

namespace Gloaming.Messaging.WorkflowBehaviour;

// A turn cancelled while one of its statements waits for another session: a start behind an open
// equal start, a reply behind a session that holds the table.
public abstract class WorkflowCancellationBehaviour(WorkflowHarness harness)
    : WorkflowSuite(harness)
{
    [Fact]
    public async Task Start_CancelledWhileItWaitsForAnEqualStart_ThrowsOperationCanceled()
    {
        var connection = await Database();
        var key = new WorkflowKey(Guid.NewGuid());
        var methods = new WorkspaceMethods();
        await using var holder = Provider.Connect(connection);
        await holder.OpenAsync(Token);
        await using var held = await Provider.BeginUnlockedAsync(holder, Token);
        await Runner(methods).StartAsync(held, key, new("workspace"), Token);
        await using var waiter = Provider.Connect(connection);
        await waiter.OpenAsync(Token);

        await AssertCancelledWhileWaitingAsync(connection, waiter, (transaction, caller) =>
            Runner(methods).StartAsync(transaction, key, new("workspace"), caller)
        );
    }

    [Fact]
    public async Task Reply_CancelledWhileItWaitsForTheTable_ThrowsOperationCanceled()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var first = await Start(connection, methods, new(Guid.NewGuid()));
        await using var waiter = Provider.Connect(connection);
        await waiter.OpenAsync(Token);
        await using var holder = await Provider.HoldTableAsync(
            waiter,
            connection,
            Processes.Schema,
            Processes.Name,
            Token
        );

        await AssertCancelledWhileWaitingAsync(connection, waiter, (transaction, caller) =>
            Runner(methods).HandleReplyAsync(transaction, first.Key, Reply(first, true), caller)
        );
    }

    private async Task AssertCancelledWhileWaitingAsync(
        string connection,
        DbConnection waiter,
        Func<DbTransaction, CancellationToken, Task> operation
    )
    {
        await using var transaction = await Provider.BeginUnlockedAsync(waiter, Token);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Provider.CancelOnceItWaitsAsync(
                waiter,
                connection,
                () => operation(transaction, caller.Token),
                caller,
                Token
            )
        );
        Assert.Equal(caller.Token, cancelled.CancellationToken);
    }
}
