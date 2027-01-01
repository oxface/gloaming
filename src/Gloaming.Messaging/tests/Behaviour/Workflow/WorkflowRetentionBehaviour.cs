using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Messaging.WorkflowBehaviour;

// Retention deletes the workflows of one type that completed before a cutoff, and what a workflow
// that is gone answers afterwards.
public abstract class WorkflowRetentionBehaviour(WorkflowHarness harness) : WorkflowSuite(harness)
{
    private const string Type = "workspace";

    private static readonly DateTimeOffset Cutoff = new(2001, 1, 10, 0, 0, 0, TimeSpan.Zero);

    // The unfinished workflows have a time before the cutoff too, which no turn gives them, so that
    // the status alone keeps them.
    [Fact]
    public async Task WorkflowRetention_WorkflowsInEveryState_DeletesOnlyItsTypeCompletedBeforeCutoff()
    {
        var connection = await Database();
        var old = new WorkflowKey(Guid.NewGuid());
        var oldOfATenant = new WorkflowKey(Guid.NewGuid(), "alpha");
        var atCutoff = new WorkflowKey(Guid.NewGuid());
        var later = new WorkflowKey(Guid.NewGuid());
        var waiting = new WorkflowKey(Guid.NewGuid());
        var awaitingInput = new WorkflowKey(Guid.NewGuid());
        var untimed = new WorkflowKey(Guid.NewGuid());
        var otherType = new WorkflowKey(Guid.NewGuid());
        await Complete(connection, old, Cutoff.AddSeconds(-1));
        await Complete(connection, oldOfATenant, Cutoff.AddYears(-1));
        await Complete(connection, atCutoff, Cutoff);
        await Complete(connection, later, Cutoff.AddSeconds(1));
        await Start(connection, new(), waiting);
        await SetCompletedAt(connection, waiting, Cutoff.AddYears(-1));
        await Start(connection, new() { PauseAtStart = true }, awaitingInput);
        await SetCompletedAt(connection, awaitingInput, Cutoff.AddYears(-1));
        await Complete(connection, untimed, Cutoff);
        await Complete(connection, otherType, Cutoff.AddYears(-1));
        await ExecuteAsync(connection, $"completed_at = NULL WHERE id = '{untimed.Id:D}'");
        await ExecuteAsync(
            connection,
            $"workflow_type = 'workspace.other' WHERE id = '{otherType.Id:D}'"
        );

        // The batch joins the caller's transaction, so its rollback keeps every workflow.
        Assert.Equal(2, await Delete(connection, commits: false));
        Assert.Equal([true, true], await AreStored(connection, old, oldOfATenant));
        Assert.Equal(2, await Delete(connection));

        Assert.Equal(
            [false, false, true, true, true, true, true, true],
            await AreStored(
                connection,
                old,
                oldOfATenant,
                atCutoff,
                later,
                waiting,
                awaitingInput,
                untimed,
                otherType
            )
        );
    }

    // The IDs are in the reverse order of the times, by which a batch takes the oldest.
    [Fact]
    public async Task WorkflowRetentionBatch_BesideMoreEligibleWorkflows_DeletesTheOldestUpToItsSize()
    {
        var connection = await Database();
        WorkflowKey[] keys = [.. Enumerable.Range(1, 5).Select(number => Key(10 - number))];
        for (int index = 0; index < keys.Length; index++)
            await Complete(connection, keys[index], Cutoff.AddDays(index - 6));

        Assert.Equal(2, await Delete(connection, 2));
        Assert.Equal([false, false, true, true, true], await AreStored(connection, keys));
        Assert.Equal(2, await Delete(connection, 2));
        Assert.Equal(1, await Delete(connection, 2));
        Assert.Equal(0, await Delete(connection, 2));
        Assert.Equal(new bool[5], await AreStored(connection, keys));
    }

    // Until the deletion, age changes nothing: each repeat gets the stored progress.
    [Fact]
    public async Task LateRepeat_OfADeletedWorkflow_FindsNoneAndAnEqualStartRunsAgain()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var key = new WorkflowKey(Guid.NewGuid());
        var first = await Start(connection, methods, key);
        var completed = await Continue(connection, methods, first, false);
        await SetCompletedAt(connection, key, Cutoff.AddYears(-1));
        Assert.Equal(completed, await Start(connection, methods, key));
        Assert.Equal(completed, await Continue(connection, methods, first, false));
        Assert.Equal(["start", "created"], methods.Invocations);

        Assert.Equal(1, await Delete(connection));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Continue(connection, methods, first, false)
        );
        await Assert.ThrowsAsync<InvalidOperationException>(() => Signal(connection, methods, key));
        await AssertStored(connection, methods, key, null, outgoing: 1);
        Assert.Equal(["start", "created"], methods.Invocations);

        var again = await Start(connection, methods, key);
        Assert.Equal(1, again.Version);
        Assert.NotEqual(first.PendingCommandId, again.PendingCommandId);
        Assert.Equal(["start", "created", "start"], methods.Invocations);

        // A reply to the deleted run answers no request of the new one.
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Continue(connection, methods, first, false)
        );
        await AssertStored(connection, methods, key, again, outgoing: 2);
    }

    // The input that a start is compared with is gone too.
    [Fact]
    public async Task Start_WithOtherInputForADeletedWorkflow_RunsIt()
    {
        var connection = await Database();
        var key = new WorkflowKey(Guid.NewGuid());
        await Complete(connection, key, Cutoff.AddYears(-1));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Start(connection, new(), key, new("different"))
        );

        Assert.Equal(1, await Delete(connection));

        Assert.Equal(1, (await Start(connection, new(), key, new("different"))).Version);
    }

    // The ID is unique across tenants only while the row exists.
    [Fact]
    public async Task Start_ForAnotherTenantOfADeletedWorkflow_RunsIt()
    {
        var connection = await Database();
        var key = new WorkflowKey(Guid.NewGuid(), "alpha");
        var other = new WorkflowKey(key.Id, "beta");
        await Complete(connection, key, Cutoff.AddYears(-1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Start(connection, new(), other));

        Assert.Equal(1, await Delete(connection));

        var methods = new WorkspaceMethods();
        var started = await Start(connection, methods, other);
        Assert.Equal(1, started.Version);
        await AssertStored(connection, methods, other, started, outgoing: 2);
        await AssertStored(connection, methods, key, null, outgoing: 2);
    }

    // A signal has no identity, so a repeat of the deleted run's signal is one for the new run.
    [Fact]
    public async Task LateSignal_AfterADeletedWorkflowWasStartedAgain_RunsInTheNewRun()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods { PauseAtStart = true };
        var key = new WorkflowKey(Guid.NewGuid());
        await Start(connection, methods, key);
        var signalled = await Signal(connection, methods, key);
        var completed = await Continue(connection, methods, signalled, true);
        Assert.Equal(WorkflowStatus.Completed, completed.Status);
        await SetCompletedAt(connection, key, Cutoff.AddYears(-1));
        Assert.Equal(1, await Delete(connection));
        await Start(connection, methods, key);

        var again = await Signal(connection, methods, key);

        Assert.Equal(2, again.Version);
        Assert.NotEqual(signalled.PendingCommandId, again.PendingCommandId);
        Assert.Equal(["start", "retry", "released", "start", "retry"], methods.Invocations);
        await AssertStored(connection, methods, key, again, outgoing: 2);
    }

    // The signal that an unfinished workflow waits for still runs beside a cutoff in the future.
    [Fact]
    public async Task Signal_ForAPausedWorkflowAfterRetentionWithAFutureCutoff_StillRuns()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods { PauseAtStart = true };
        var key = new WorkflowKey(Guid.NewGuid());
        await Start(connection, methods, key);

        Assert.Equal(0, await Delete(connection, before: DateTimeOffset.UtcNow.AddYears(1)));

        Assert.Equal(2, (await Signal(connection, methods, key)).Version);
    }

    [Fact]
    public async Task WorkflowRetention_WithAnInvalidTypeOrBatchSize_IsRejectedBeforeUsingTheTransaction()
    {
        var connection = await Database();
        await using var db = Context(connection);
        await using var tx = await db.Database.BeginTransactionAsync(Token);
        var ended = tx.GetDbTransaction();
        await tx.RollbackAsync(Token);

        foreach (int size in new[] { 0, MessagingStorageRules.MaxRetentionBatchSize + 1 })
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>("batchSize", () =>
                Retention().DeleteCompletedBatchAsync(ended, Type, Cutoff, size, Token)
            );

        await Assert.ThrowsAsync<ArgumentException>("workflowType", () =>
            Retention().DeleteCompletedBatchAsync(ended, "workspace ", Cutoff, 1, Token)
        );
        await Assert.ThrowsAsync<ArgumentNullException>("transaction", () =>
            Retention().DeleteCompletedBatchAsync(null!, Type, Cutoff, 1, Token)
        );
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Retention().DeleteCompletedBatchAsync(ended, Type, Cutoff, 1, Token)
        );
    }

    private async Task<int> Delete(
        string connection,
        int batchSize = 100,
        bool commits = true,
        DateTimeOffset? before = null
    )
    {
        await using var db = Context(connection);
        await using var tx = await db.Database.BeginTransactionAsync(Token);
        int deleted = await Retention()
            .DeleteCompletedBatchAsync(
                tx.GetDbTransaction(),
                Type,
                before ?? Cutoff,
                batchSize,
                Token
            );
        if (commits)
            await tx.CommitAsync(Token);
        else
            await tx.RollbackAsync(Token);

        return deleted;
    }

    private async Task<WorkflowSnapshot<WorkspaceState>> Signal(
        string connection,
        WorkspaceMethods methods,
        WorkflowKey key
    )
    {
        await using var db = Context(connection);
        await using var tx = await db.Database.BeginTransactionAsync(Token);
        var next = await Runner(methods)
            .SignalAsync(tx.GetDbTransaction(), key, new RetryRelease(), Token);
        await tx.CommitAsync(Token);
        return next;
    }

    private async Task ExecuteAsync(string connection, string change)
    {
        await using var db = Context(connection);
        string sql = $"UPDATE {Provider.Table(Processes.Schema, Processes.Name)} SET {change}";
        Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(sql, Token));
    }

    private static WorkflowKey Key(int number) =>
        new(new Guid($"00000000-0000-0000-0000-{number:D12}"));
}
