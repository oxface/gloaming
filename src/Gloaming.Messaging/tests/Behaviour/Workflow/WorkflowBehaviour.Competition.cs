using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Messaging.WorkflowBehaviour;

// Two operations on one workflow, each in its own transaction. The second waits until the first
// ends and then answers as if it had been called after it. The first runs on a connection without
// EF, the second through a context.
public abstract partial class WorkflowBehaviour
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

    // The turn runs on its own connection string, which can name another login, and after a step
    // that prepares its transaction.
    protected async Task AssertTurnWaitsForAnOpenStart(
        string connection,
        string turnConnection,
        WorkflowKey key,
        bool signal,
        bool startCommits,
        Func<DbTransaction, Task>? prepareTurn = null
    )
    {
        var methods = new WorkspaceMethods { PauseAtStart = signal };
        var workflow = Runner(methods);
        var (_, turn) = await Compete(
            connection,
            turnConnection,
            startCommits,
            transaction => workflow.StartAsync(transaction, key, new("workspace"), Token),
            async (transaction, started) =>
            {
                if (prepareTurn is not null)
                    await prepareTurn(transaction);

                return signal
                    ? await workflow.SignalAsync(transaction, key, new RetryRelease(), Token)
                    : await workflow.HandleReplyAsync(
                        transaction,
                        key,
                        Reply(started, true),
                        Token
                    );
            }
        );

        if (!startCommits)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => turn);
            Assert.Equal(["start"], methods.Invocations);
            await AssertStored(connection, methods, key, null, 0);
            return;
        }

        var second = await turn;
        Assert.Equal(2, second.Version);
        await AssertStored(connection, methods, key, second, signal ? 1 : 2);
    }

    // Waits until the competitor waits for the open transaction, where the database shows it.
    protected virtual async Task WaitUntilBlocked(string connection, Task competitor)
    {
        await Provider.WaitForBlockedSessionAsync(connection, Token);
        Assert.False(competitor.IsCompleted);
    }

    // Ends the first transaction once the second operation waits for it. The second commits even
    // after a refusal, so anything a refused operation wrote would be stored.
    private Task<(T First, Task<T> Competitor)> Compete<T>(
        string connection,
        bool firstCommits,
        Func<DbTransaction, Task<T>> operation
    ) =>
        Compete(connection, connection, firstCommits, operation, (transaction, _) =>
            operation(transaction)
        );

    private async Task<(T First, Task<T> Competitor)> Compete<T>(
        string connection,
        string competitorConnection,
        bool firstCommits,
        Func<DbTransaction, Task<T>> operation,
        Func<DbTransaction, T, Task<T>> competing
    )
    {
        await using var plain = Provider.Connect(connection);
        await plain.OpenAsync(Token);
        await using var open = await plain.BeginTransactionAsync(Token);
        var first = await operation(open);
        var competitor = Task.Run(
            async () =>
            {
                await using var db = Context(competitorConnection);
                await using var tx = await db.Database.BeginTransactionAsync(Token);
                try
                {
                    return await competing(tx.GetDbTransaction(), first);
                }
                finally
                {
                    await tx.CommitAsync(Token);
                }
            },
            Token
        );
        await WaitUntilBlocked(connection, competitor);
        if (firstCommits)
            await open.CommitAsync(Token);
        else
            await open.RollbackAsync(Token);

        return (first, competitor.WaitAsync(TimeSpan.FromSeconds(30), Token));
    }
}
