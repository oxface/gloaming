using System.Data;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Messaging.WorkflowBehaviour;

// The workflow behaviours plus the isolation a turn requires. Only a database with concurrent
// writers depends on it, so PostgreSQL's and SQL Server's suites derive this class; SQLite's
// derives WorkflowBehaviour, because SQLite accepts every level.
public abstract class ServerWorkflowBehaviour(TestDatabase provider) : WorkflowBehaviour(provider)
{
    [Theory]
    [InlineData(IsolationLevel.ReadUncommitted)]
    [InlineData(IsolationLevel.RepeatableRead)]
    [InlineData(IsolationLevel.Snapshot)]
    [InlineData(IsolationLevel.Serializable)]
    public async Task Turn_InAnotherIsolationThanReadCommitted_IsRejectedWhileAReadIsAccepted(
        IsolationLevel isolation
    )
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var first = await Start(connection, methods, new(Guid.NewGuid()));
        await using (var db = Context(connection))
        {
            await using var tx = await db.Database.BeginTransactionAsync(isolation, Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Runner(methods)
                    .HandleReplyAsync(tx.GetDbTransaction(), first.Key, Reply(first, true), Token)
            );
            Assert.Equal(first, await Read(db, Runner(methods), first.Key));
            await tx.CommitAsync(Token);
        }

        await AssertStored(connection, methods, first.Key, first, 1);
    }
}
