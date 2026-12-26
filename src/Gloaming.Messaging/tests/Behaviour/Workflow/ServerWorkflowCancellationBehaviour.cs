using System.Data.Common;

namespace Gloaming.Messaging.WorkflowBehaviour;

// A turn cancelled while one of its statements waits on the server: a start behind an open equal
// start, a reply behind an open reader of the table. Only a database with concurrent writers has such a
// wait.
public abstract class ServerWorkflowCancellationBehaviour(WorkflowHarness harness)
    : WorkflowSuite(harness)
{
    [Fact]
    public async Task Start_CancelledWhileItWaitsForAnEqualStart_ThrowsOperationCanceled()
    {
        var connection = await Database();
        var key = new WorkflowKey(Guid.NewGuid());
        var methods = new WorkspaceMethods();

        await CancelledWhileWaitingAsync(
            connection,
            async holder => await Runner(methods).StartAsync(holder, key, new("workspace"), Token),
            (transaction, caller) =>
                Runner(methods).StartAsync(transaction, key, new("workspace"), caller)
        );
    }

    [Fact]
    public async Task Reply_CancelledWhileItWaitsForTheTable_ThrowsOperationCanceled()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var first = await Start(connection, methods, new(Guid.NewGuid()));

        await CancelledWhileWaitingAsync(
            connection,
            async holder =>
            {
                await using var hold = holder.Connection!.CreateCommand();
                hold.Transaction = holder;
                hold.CommandText = Provider.LockTableSql(Processes.Schema, Processes.Name);
                await hold.ExecuteNonQueryAsync(Token);
            },
            (transaction, caller) =>
                Runner(methods).HandleReplyAsync(transaction, first.Key, Reply(first, true), caller)
        );
    }

    private async Task CancelledWhileWaitingAsync(
        string connection,
        Func<DbTransaction, Task> hold,
        Func<DbTransaction, CancellationToken, Task> operation
    )
    {
        await using var holder = Provider.Connect(connection);
        await holder.OpenAsync(Token);
        await using var held = await holder.BeginTransactionAsync(
            System.Data.IsolationLevel.ReadCommitted,
            Token
        );
        await hold(held);
        await using var waiter = Provider.Connect(connection);
        await waiter.OpenAsync(Token);
        await using var transaction = await waiter.BeginTransactionAsync(
            System.Data.IsolationLevel.ReadCommitted,
            Token
        );
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var waiting = operation(transaction, caller.Token);
        await Provider.WaitForBlockedSessionAsync(connection, Token);
        await caller.CancelAsync();

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(caller.Token, cancelled.CancellationToken);
    }
}
