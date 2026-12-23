using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.WorkflowBehaviour;

// The workflow behaviours plus two turns open at once, which optimistic concurrency resolves. Only
// a database with concurrent writers reaches it, so PostgreSQL's and SQL Server's suites derive
// this class; SQLite's derives WorkflowBehaviour and proves that a second turn cannot begin.
public abstract class ServerWorkflowBehaviour(TestDatabase provider) : WorkflowBehaviour(provider)
{
    [Fact]
    public async Task CompetingTurn_LosingTheRace_FailsOnSaveAndItsRequestRollsBackWithTheCallerTransaction()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var first = await Start(connection, methods, new(Guid.NewGuid()));
        await using var winner = Context(connection);
        await using var loser = Context(connection);
        await using var winningTx = await winner.Database.BeginTransactionAsync(Token);
        await using var losingTx = await loser.Database.BeginTransactionAsync(Token);
        var committed = await Runner(winner, methods)
            .HandleReplyAsync(first.Key, Reply(first, true), Token);
        var rejected = await Runner(loser, methods)
            .HandleReplyAsync(first.Key, Reply(first, true), Token);
        Assert.NotEqual(committed.PendingCommandId, rejected.PendingCommandId);
        await winner.SaveChangesAsync(Token);
        await winningTx.CommitAsync(Token);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => loser.SaveChangesAsync(Token));
        await losingTx.RollbackAsync(Token);
        await using var observer = Context(connection);
        Assert.Equal(committed, await Runner(observer, methods).ReadAsync(first.Key, Token));
        Assert.Equal(2, await Outgoing(observer));
        Assert.Equal(0, await Outgoing(observer, MessageId(rejected.PendingCommandId)));
    }
}
