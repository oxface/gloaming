using System.Text.Json;
using Gloaming.Messaging.Workflows;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.WorkflowBehaviour;

public abstract partial class WorkflowBehaviour
{
    [Fact]
    public async Task Signal_WhileAReplyIsPendingOrOfAnotherType_IsRejected()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var first = await Start(connection, methods, new(Guid.NewGuid()));
        await using (var db = Context(connection))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            Assert.Equal(
                "This workflow is not waiting for the supplied signal.",
                (
                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        Runner(methods)
                            .SignalAsync(
                                tx.GetDbTransaction(),
                                first.Key,
                                new RetryRelease(),
                                Token
                            )
                    )
                ).Message
            );
        }

        var activate = await Continue(connection, methods, first, true);
        var release = await Continue(connection, methods, activate, false);
        await Continue(connection, methods, release, false);
        await using var intervention = Context(connection);
        await using var interventionTx = await intervention.Database.BeginTransactionAsync(Token);
        Assert.Equal(
            "This workflow is not waiting for the supplied signal.",
            (
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    Runner(methods)
                        .SignalAsync(
                            interventionTx.GetDbTransaction(),
                            first.Key,
                            new SetupWorkspace("wrong-signal"),
                            Token
                        )
                )
            ).Message
        );
        Assert.DoesNotContain("retry", methods.Invocations);
    }

    [Fact]
    public async Task State_ChangedByAMethodThatThenThrows_LeavesTheWorkflowAndOutboxUnchanged()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var first = await Start(connection, methods, new(Guid.NewGuid()));
        methods.ThrowAfterCandidateMutation = true;
        await using (var db = Context(connection))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            Assert.Equal(
                "Consumer method failed after changing its detached candidate.",
                (
                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        Runner(methods)
                            .HandleReplyAsync(
                                tx.GetDbTransaction(),
                                first.Key,
                                Reply(first, true),
                                Token
                            )
                    )
                ).Message
            );
            await tx.CommitAsync(Token);
        }

        await AssertStored(connection, methods, first.Key, first, 1);
    }

    [Fact]
    public async Task Start_RolledBack_LeavesNoWorkflowOrRequestAndCanBeRepeated()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var key = new WorkflowKey(Guid.NewGuid());
        await using (var db = Context(connection))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            await Runner(methods).StartAsync(tx.GetDbTransaction(), key, new("workspace"), Token);
            await tx.RollbackAsync(Token);
        }

        await AssertStored(connection, methods, key, null, 0);
        Assert.Equal(1, (await Start(connection, methods, key)).Version);
    }

    [Fact]
    public async Task Reply_RolledBack_LeavesTheRequestPendingAndCanBeRetried()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var first = await Start(connection, methods, new(Guid.NewGuid()));
        await using (var db = Context(connection))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            await Runner(methods)
                .HandleReplyAsync(tx.GetDbTransaction(), first.Key, Reply(first, true), Token);
            await tx.RollbackAsync(Token);
        }

        await AssertStored(connection, methods, first.Key, first, 1);
        Assert.Equal(2, (await Continue(connection, methods, first, true)).Version);
    }

    [Fact]
    public async Task Reply_WithACancelledToken_IsCancelledAndLeavesTheWorkflowUnchanged()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var first = await Start(connection, methods, new(Guid.NewGuid()));
        await using var db = Context(connection);
        await using var tx = await db.Database.BeginTransactionAsync(Token);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Runner(methods)
                .HandleReplyAsync(
                    tx.GetDbTransaction(),
                    first.Key,
                    Reply(first, true),
                    cancelled.Token
                )
        );
        Assert.Equal(first, await Read(db, Runner(methods), first.Key));
    }
}
