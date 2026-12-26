using Gloaming.Messaging.WorkflowBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Gloaming.Messaging.Postgres.Tests;

public sealed class PostgresWorkflowCompetitionTests(PostgreSqlFixture postgres)
    : WorkflowCompetitionBehaviour(new PostgresWorkflowHarness(postgres))
{
    // Documented limit: a turn waits for an open start, so two transactions that each start a
    // workflow and then signal the other's wait for each other.
    [Fact]
    public async Task Signals_ForEachOthersOpenStart_DeadlockOneTransaction()
    {
        string connection = await Database();
        var workflow = Runner(new WorkspaceMethods { PauseAtStart = true });
        var firstKey = new WorkflowKey(Guid.NewGuid());
        var secondKey = new WorkflowKey(Guid.NewGuid());
        await using var first = Context(connection);
        await using var second = Context(connection);
        await using var firstTx = await first.Database.BeginTransactionAsync(Token);
        await using var secondTx = await second.Database.BeginTransactionAsync(Token);
        await workflow.StartAsync(firstTx.GetDbTransaction(), firstKey, new("first"), Token);
        await workflow.StartAsync(secondTx.GetDbTransaction(), secondKey, new("second"), Token);

        var firstTurn = SignalOn(firstTx, secondKey);
        await Provider.WaitForBlockedSessionAsync(connection, Token);
        Assert.False(firstTurn.IsCompleted);
        var secondTurn = SignalOn(secondTx, firstKey);

        // The victim's start rolls back with it, so the survivor's signal then finds no workflow.
        Exception?[] failures =
        [
            await Record.ExceptionAsync(() => firstTurn),
            await Record.ExceptionAsync(() => secondTurn),
        ];
        var victim = Assert.Single(failures.OfType<PostgresException>());
        Assert.Equal(PostgresErrorCodes.DeadlockDetected, victim.SqlState);
        Assert.Single(failures.OfType<InvalidOperationException>());

        Task SignalOn(IDbContextTransaction transaction, WorkflowKey key) =>
            workflow.SignalAsync(transaction.GetDbTransaction(), key, new RetryRelease(), Token);
    }
}
