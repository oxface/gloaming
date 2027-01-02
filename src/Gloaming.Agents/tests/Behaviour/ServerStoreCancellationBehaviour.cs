using Gloaming.Tests.Infrastructure;

namespace Gloaming.Agents.Behaviour;

// What a caller who cancelled receives from the three stores while a statement of theirs waits on the
// server for another session's lock. A single-writer database shows no such wait.
public abstract class ServerStoreCancellationBehaviour(TestDatabase provider)
    : StoreCancellationBehaviour(provider)
{
    [Theory]
    [InlineData("checkpoint", "agent_checkpoints")]
    [InlineData("checkpoint index", "agent_checkpoints")]
    [InlineData("checkpoint append", "agent_checkpoints")]
    [InlineData("checkpoint append to a parent", "agent_checkpoints")]
    [InlineData("transcript read", "conversation_entries")]
    [InlineData("transcript read backwards", "conversation_entries")]
    [InlineData("transcript read whole", "conversation_entries")]
    [InlineData("transcript append", "conversation_entries")]
    [InlineData("transcript append with a head", "conversation_heads")]
    [InlineData("transcript removal", "conversation_entries")]
    [InlineData("history removal", "agent_history")]
    [InlineData("checkpoint removal", "agent_checkpoints")]
    [InlineData("history load", "agent_history")]
    [InlineData("history store", "agent_history")]
    public async Task StoreOperation_CancelledWhileItsFirstStatementWaits_ThrowsTheCallersCancellation(
        string operation,
        string table
    )
    {
        var connection = await DatabaseAsync();
        await using var holder = Provider.Connect(connection);
        await holder.OpenAsync(Token);
        await using var holding = await holder.BeginTransactionAsync(Token);

        await CancelWhileItWaitsAsync(connection, operation, async () =>
        {
            await using var hold = holder.CreateCommand();
            hold.Transaction = holding;
            hold.CommandText = Provider.LockTableSql("documents", table);
            await hold.ExecuteNonQueryAsync(Token);
        });
    }

    // Another session holds the sequence that the append read as free, so the append reaches its save
    // and waits there.
    [Theory]
    [InlineData("checkpoint append")]
    [InlineData("transcript append")]
    [InlineData("transcript append with a head")]
    public async Task StoreAppend_CancelledWhileItsSaveWaits_ThrowsTheCallersCancellation(
        string operation
    )
    {
        var connection = await DatabaseAsync();
        await using var holder = Open(connection);
        await using var holding = await holder.Database.BeginTransactionAsync(Token);

        await CancelWhileItWaitsAsync(connection, operation, async () =>
            await (await OperationAsync(holder, operation))(Token)
        );
    }

    private async Task CancelWhileItWaitsAsync(
        string connection,
        string operation,
        Func<Task> holdAsync
    )
    {
        await using var database = OpenFor(operation, connection);
        var run = await OperationAsync(database, operation);
        // Only the transcript requires the caller's transaction.
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await holdAsync();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var waiting = run(caller.Token);
        await Provider.WaitForBlockedSessionAsync(connection, Token);

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CancelledWait.CancelAsync(waiting, caller)
        );
        Assert.Equal(caller.Token, cancelled.CancellationToken);
    }
}
