using System.Data;
using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.WorkflowBehaviour;

// A turn is part of its caller's transaction: it commits and rolls back with it, and a method can't end
// or replace it.
public abstract class WorkflowTransactionBehaviour(WorkflowHarness harness) : WorkflowSuite(harness)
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
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Runner(methods)
                    .SignalAsync(tx.GetDbTransaction(), first.Key, new RetryRelease(), Token)
            );
        }

        var activate = await Continue(connection, methods, first, true);
        var release = await Continue(connection, methods, activate, false);
        await Continue(connection, methods, release, false);
        await using var intervention = Context(connection);
        await using var interventionTx = await intervention.Database.BeginTransactionAsync(Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Runner(methods)
                .SignalAsync(
                    interventionTx.GetDbTransaction(),
                    first.Key,
                    new SetupWorkspace("wrong-signal"),
                    Token
                )
        );
        Assert.DoesNotContain("retry", methods.Invocations);

        // The workflow is waiting: the signal it waits for runs.
        await Runner(methods)
            .SignalAsync(interventionTx.GetDbTransaction(), first.Key, new RetryRelease(), Token);
        Assert.Contains("retry", methods.Invocations);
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
            await Assert.ThrowsAsync<WorkspaceMethodException>(() =>
                Runner(methods)
                    .HandleReplyAsync(tx.GetDbTransaction(), first.Key, Reply(first, true), Token)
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

    // The turn's row and request belong to the caller's transaction. Once consumer code ends it,
    // SqlClient would run the remaining statements in autocommit.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Start_WhoseMethodEndsTheTransaction_FailsAndStoresNothing(bool commits)
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var key = new WorkflowKey(Guid.NewGuid());
        await using (var db = Context(connection))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            methods.DuringStart = () => End(tx.GetDbTransaction(), commits);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Runner(methods).StartAsync(tx.GetDbTransaction(), key, new("workspace"), Token)
            );
        }

        Assert.Equal(["start"], methods.Invocations);
        await AssertStored(connection, methods, key, null, 0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reply_WhoseMethodEndsTheTransaction_FailsAndLeavesTheRequestPending(
        bool commits
    )
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var first = await Start(connection, methods, new(Guid.NewGuid()));
        await using (var db = Context(connection))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            methods.DuringCreated = () => End(tx.GetDbTransaction(), commits);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Runner(methods)
                    .HandleReplyAsync(tx.GetDbTransaction(), first.Key, Reply(first, true), Token)
            );
        }

        Assert.Equal(["start", "created"], methods.Invocations);
        await AssertStored(connection, methods, first.Key, first, 1);
    }

    // The method's own transaction is open when the turn goes on. Npgsql hands out the ended
    // transaction's object again for it, so the caller's looks live.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Start_WhoseMethodBeginsAnotherTransaction_FailsAndStoresNothing(bool commits)
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var key = new WorkflowKey(Guid.NewGuid());
        await using (var db = Context(connection))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            DbTransaction? another = null;
            methods.DuringStart = () => another = Replace(tx.GetDbTransaction(), commits);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Runner(methods).StartAsync(tx.GetDbTransaction(), key, new("workspace"), Token)
            );
            await another!.CommitAsync(Token);
        }

        Assert.Equal(["start"], methods.Invocations);
        await AssertStored(connection, methods, key, null, 0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reply_WhoseMethodBeginsAnotherTransaction_FailsAndLeavesTheRequestPending(
        bool commits
    )
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var first = await Start(connection, methods, new(Guid.NewGuid()));
        await using (var db = Context(connection))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            DbTransaction? another = null;
            methods.DuringCreated = () => another = Replace(tx.GetDbTransaction(), commits);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Runner(methods)
                    .HandleReplyAsync(tx.GetDbTransaction(), first.Key, Reply(first, true), Token)
            );
            await another!.CommitAsync(Token);
        }

        Assert.Equal(["start", "created"], methods.Invocations);
        await AssertStored(connection, methods, first.Key, first, 1);
    }

    private static void End(DbTransaction transaction, bool commits)
    {
        if (commits)
            transaction.Commit();
        else
            transaction.Rollback();
    }

    private static DbTransaction Replace(DbTransaction transaction, bool commits)
    {
        var connection = transaction.Connection!;
        End(transaction, commits);
        return connection.BeginTransaction();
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

    // The caller's context has nothing to save: a turn writes its row and request itself.
    [Fact]
    public async Task Turn_CommittedWithoutSavingTheContext_IsStoredWithItsRequest()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var first = await Start(connection, methods, new(Guid.NewGuid()));
        WorkflowSnapshot<WorkspaceState> next;
        await using (var db = Context(connection))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            next = await Runner(methods)
                .HandleReplyAsync(tx.GetDbTransaction(), first.Key, Reply(first, true), Token);
            Assert.Empty(db.ChangeTracker.Entries());
            await tx.CommitAsync(Token);
        }

        await AssertStored(connection, methods, first.Key, next, 2);
    }

    [Fact]
    public async Task Save_OnTheContextOfARolledBackTurn_StoresTheBusinessChangeAndNoTurn()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var first = await Start(connection, methods, new(Guid.NewGuid()));
        await using (var db = Context(connection))
        {
            db.Add(new Note(Guid.NewGuid()));
            await using (var tx = await db.Database.BeginTransactionAsync(Token))
            {
                await Runner(methods)
                    .HandleReplyAsync(tx.GetDbTransaction(), first.Key, Reply(first, true), Token);
                await tx.RollbackAsync(Token);
            }

            Assert.Equal(1, await db.SaveChangesAsync(Token));
        }

        await AssertStored(connection, methods, first.Key, first, 1);
    }

    // As when EF's retry repeats the operation on the same context after a lost commit.
    [Fact]
    public async Task Reply_RetriedOnTheContextOfARolledBackTurn_StoresOneTurn()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var first = await Start(connection, methods, new(Guid.NewGuid()));
        var reply = Reply(first, true);
        WorkflowSnapshot<WorkspaceState> next;
        await using (var db = Context(connection))
        {
            await using (var lost = await db.Database.BeginTransactionAsync(Token))
            {
                await Runner(methods)
                    .HandleReplyAsync(lost.GetDbTransaction(), first.Key, reply, Token);
                await lost.RollbackAsync(Token);
            }

            await using var retry = await db.Database.BeginTransactionAsync(Token);
            next = await Runner(methods)
                .HandleReplyAsync(retry.GetDbTransaction(), first.Key, reply, Token);
            await retry.CommitAsync(Token);
        }

        Assert.Equal(2, next.Version);
        await AssertStored(connection, methods, first.Key, next, 2);
    }

    // The turn's lock keeps every other transaction out, so only its own can change the row.
    [Fact]
    public async Task WorkflowRow_ChangedByTheTurnsOwnTransaction_FailsTheTurnBeforeItsRequest()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var first = await Start(connection, methods, new(Guid.NewGuid()));
        await using (var db = Context(connection))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            string update =
                $"UPDATE {Provider.Table(Processes.Schema, Processes.Name)} SET version = 9";
            methods.DuringCreated = () => db.Database.ExecuteSqlRaw(update);
            await Assert.ThrowsAsync<DBConcurrencyException>(() =>
                Runner(methods)
                    .HandleReplyAsync(tx.GetDbTransaction(), first.Key, Reply(first, true), Token)
            );
            Assert.Equal(1, await Outgoing(db));
        }

        await AssertStored(connection, methods, first.Key, first, 1);
    }
}
