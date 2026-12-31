using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.StorageBehaviour;

// What only a database with row locks can keep: generations that don't wait for each other, and a
// cancelled token that ends a wait for a lock.
public abstract class ServerRecurrenceCompetitionBehaviour<TStore>
    : RecurrenceCompetitionBehaviour<TStore>
{
    // The first planner has written nothing yet, so only the lock of its read can hold the second
    // back. Without it both would stage the occurrence.
    [Fact]
    public async Task Planning_BesideAPlannerThatHasOnlyRead_WaitsAndStagesNothing()
    {
        await using var harness = await HarnessAsync();
        var key = await RegisteredAsync(harness);
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var proceed = new ManualResetEventSlim();
        var first = Task.Run(
            () =>
                harness.CommitAsync(transaction =>
                    PlanAsync(harness, transaction, key, beforeStaging: () =>
                    {
                        read.SetResult();
                        Assert.True(proceed.Wait(Bound, Token));
                    })
                ),
            Token
        );
        await read.Task.WaitAsync(Bound, Token);

        var second = PlanAsync(harness, key);
        await harness.WaitUntilBlockedAsync(second);
        proceed.Set();

        Assert.Equal(new(1, 0, false), await first.WaitAsync(Bound, Token));
        Assert.Equal(new(0, 0, false), await second.WaitAsync(Bound, Token));
        Assert.Equal(1L, await harness.CountAsync(harness.DueIntentTable));
    }

    // Another generation of the same schedule is the closest key. A call that waits after all is
    // cancelled, so it ends before the harness is disposed.
    [Fact]
    public async Task Operations_BesideOpenPlanningOfAnotherGeneration_DoNotWait()
    {
        await using var harness = await HarnessAsync();
        var held = await RegisteredAsync(harness);
        var other = new RecurringIntentKey(held.ScopeKey, held.ScheduleId, Guid.NewGuid());
        await using var open = await harness.Storage.BeginAsync();
        Assert.Equal(new(1, 0, false), await PlanAsync(harness, open.Transaction, held));

        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(Token);
        bounded.CancelAfter(Bound);
        await harness.CommitAsync(async transaction =>
        {
            await RegisterAsync(harness, transaction, other, bounded.Token);
            Assert.Equal(
                new(1, 0, false),
                await PlanAsync(harness, transaction, other, bounded.Token)
            );
            Assert.Equal(
                new(1, false),
                await harness.Recurrence.StopAsync(transaction, other, 10, bounded.Token)
            );
        });
        await open.CommitAsync();
    }

    [Fact]
    public async Task Planning_CancelledWhileItWaitsForAnotherPlanner_ThrowsAndCanBeRepeated()
    {
        await using var harness = await HarnessAsync();
        var key = await RegisteredAsync(harness);
        await using var first = await harness.Storage.BeginAsync();
        await PlanAsync(harness, first.Transaction, key);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var waiting = harness.CommitAsync(transaction =>
            PlanAsync(harness, transaction, key, stop.Token)
        );
        await harness.WaitUntilBlockedAsync(waiting);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CancelledWait.CancelAsync(waiting, stop)
        );
        await first.RollbackAsync();

        Assert.Equal(0L, await harness.CountAsync(harness.DueIntentTable));
        Assert.Equal(new(1, 0, false), await PlanAsync(harness, key));
    }
}
