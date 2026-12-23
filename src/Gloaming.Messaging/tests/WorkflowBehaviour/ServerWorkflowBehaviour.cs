using System.Data;
using Gloaming.Messaging.Workflows;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Messaging.WorkflowBehaviour;

// The workflow behaviours plus the isolation a turn requires and the race of two starts that both
// found no row. Only a database with concurrent writers depends on them, so PostgreSQL's and SQL
// Server's suites derive this class; SQLite's derives WorkflowBehaviour, because SQLite accepts
// every level and its second writer waits before it reads.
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

    // Neither start can wait for the other's row in its first read, so the insert has to wait. On SQL
    // Server this catches a missing insert lock reliably only with READ_COMMITTED_SNAPSHOT on, which
    // the fixture's databases have.
    [Fact]
    public async Task Start_BesideAnEqualStartThatAlsoFoundNoRow_AnswersWithTheOneStoredWorkflow()
    {
        var connection = await Database();
        var key = new WorkflowKey(Guid.NewGuid());
        using var bothCalled = new Barrier(2);

        var answers = await Task.WhenAll(Compete(), Compete());

        Assert.Equal(answers[0], answers[1]);
        await AssertStored(connection, new(), key, answers[0], 1);

        Task<WorkflowSnapshot<WorkspaceState>> Compete() =>
            Task.Run(
                () =>
                    Start(
                        connection,
                        new()
                        {
                            DuringStart = () =>
                                Assert.True(
                                    bothCalled.SignalAndWait(TimeSpan.FromSeconds(30), Token)
                                ),
                        },
                        key
                    ),
                Token
            );
    }
}
