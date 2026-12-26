using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Messaging.WorkflowBehaviour;

// Two operations on one workflow, each in its own transaction. The second waits until the first
// ends and then answers as if it had been called after it. The first runs on a connection without
// EF, the second through a context.
public abstract class WorkflowCompetitionBehaviour(WorkflowHarness harness) : WorkflowSuite(harness)
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Start_BesideAnOpenEqualStart_WaitsAndStoresOneWorkflow(bool firstCommits)
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var key = new WorkflowKey(Guid.NewGuid());
        var (first, competitor) = await Compete(connection, firstCommits, transaction =>
            Runner(methods).StartAsync(transaction, key, new("workspace"), Token)
        );

        var second = await competitor;

        Assert.Equal(firstCommits, first == second);
        await AssertStored(connection, methods, key, second, 1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Start_BesideAnOpenStartWithOtherInput_WaitsAndIsRejectedOnlyIfThatCommits(
        bool firstCommits
    )
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var key = new WorkflowKey(Guid.NewGuid());
        var names = new Queue<string>(["first", "second"]);
        var (first, competitor) = await Compete(connection, firstCommits, transaction =>
            Runner(methods).StartAsync(transaction, key, new(names.Dequeue()), Token)
        );

        var stored = first;
        if (firstCommits)
            await Assert.ThrowsAsync<InvalidOperationException>(() => competitor);
        else
            stored = await competitor;

        await AssertStored(connection, methods, key, stored, 1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reply_BesideAnOpenTurnForAnEqualReply_WaitsAndStoresOneTurn(bool firstCommits)
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var started = await Start(connection, methods, new(Guid.NewGuid()));
        var (first, competitor) = await Compete(connection, firstCommits, transaction =>
            Runner(methods).HandleReplyAsync(transaction, started.Key, Reply(started, true), Token)
        );

        var second = await competitor;

        Assert.Equal(firstCommits, first == second);
        Assert.Equal(2, second.Version);
        Assert.Equal(firstCommits ? 1 : 2, methods.Invocations.Count(name => name == "created"));
        await AssertStored(connection, methods, started.Key, second, 2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Signal_BesideAnOpenTurnForTheSameSignal_WaitsAndIsRejectedOnlyIfThatCommits(
        bool firstCommits
    )
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var paused = await Start(connection, methods, new(Guid.NewGuid()));
        paused = await Continue(connection, methods, paused, true);
        paused = await Continue(connection, methods, paused, false);
        paused = await Continue(connection, methods, paused, false);
        var (first, competitor) = await Compete(connection, firstCommits, transaction =>
            Runner(methods).SignalAsync(transaction, paused.Key, new RetryRelease(), Token)
        );

        var stored = first;
        if (firstCommits)
            await Assert.ThrowsAsync<InvalidOperationException>(() => competitor);
        else
            stored = await competitor;

        Assert.Equal(paused.Version + 1, stored.Version);
        await AssertStored(connection, methods, paused.Key, stored, 4);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task Turn_BesideAnOpenStart_WaitsAndRunsOnlyIfThatCommits(
        bool signal,
        bool startCommits
    )
    {
        var connection = await Database();
        await AssertTurnWaitsForAnOpenStart(
            connection,
            connection,
            new(Guid.NewGuid()),
            signal,
            startCommits
        );
    }
}
