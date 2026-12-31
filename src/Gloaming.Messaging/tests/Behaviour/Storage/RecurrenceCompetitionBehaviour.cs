using Gloaming.Messaging.StorageAuthoring;

namespace Gloaming.Messaging.StorageBehaviour;

// Two operations on one generation, or on its occurrence, each in its own transaction. The second
// waits until the first ends and then answers as if it had been called after it.
public abstract class RecurrenceCompetitionBehaviour<TStore> : RecurrenceSuite<TStore>
{
    protected static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    // A fresh database with the outbox, due-intent and generation tables.
    protected abstract Task<RecurrenceHarness<TStore>> HarnessAsync();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Planning_DuringOpenPlanning_WaitsAndStagesTheOccurrenceOnlyAfterARollback(
        bool firstCommits
    )
    {
        await using var harness = await HarnessAsync();
        var key = await RegisteredAsync(harness);
        await using var first = await harness.Storage.BeginAsync();
        Assert.Equal(new(1, 0, false), await PlanAsync(harness, first.Transaction, key));

        var second = Compete(() => PlanAsync(harness, key));
        await harness.WaitUntilBlockedAsync(second);
        if (firstCommits)
            await first.CommitAsync();
        else
            await first.RollbackAsync();

        Assert.Equal(new(firstCommits ? 0 : 1, 0, false), await second.WaitAsync(Bound, Token));
        Assert.Equal(1L, await harness.CountAsync(harness.DueIntentTable));
    }

    [Fact]
    public async Task Stop_DuringOpenPlanning_WaitsAndSuppressesTheOccurrenceItCommitted()
    {
        await using var harness = await HarnessAsync();
        var key = await RegisteredAsync(harness);
        await using var planning = await harness.Storage.BeginAsync();
        Assert.Equal(new(1, 0, false), await PlanAsync(harness, planning.Transaction, key));

        var stop = Compete(() => StopAsync(harness, key));
        await harness.WaitUntilBlockedAsync(stop);
        await planning.CommitAsync();

        Assert.Equal(new(1, false), await stop.WaitAsync(Bound, Token));
        Assert.Equal(1L, await IntentsAsync(harness, DueIntentState.Suppressed));
        Assert.Equal(1L, await StoppedAsync(harness));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Planning_DuringAnOpenStop_WaitsAndStagesOnlyAfterARollback(bool stopCommits)
    {
        await using var harness = await HarnessAsync();
        var key = await RegisteredAsync(harness);
        await using var stop = await harness.Storage.BeginAsync();
        Assert.Equal(
            new(0, false),
            await harness.Recurrence.StopAsync(stop.Transaction, key, 10, Token)
        );

        var planning = Compete(() => PlanAsync(harness, key));
        await harness.WaitUntilBlockedAsync(planning);
        if (stopCommits)
            await stop.CommitAsync();
        else
            await stop.RollbackAsync();

        Assert.Equal(new(stopCommits ? 0 : 1, 0, false), await planning.WaitAsync(Bound, Token));
        Assert.Equal(stopCommits ? 0L : 1L, await harness.CountAsync(harness.DueIntentTable));
        Assert.Equal(stopCommits ? 1L : 0L, await StoppedAsync(harness));
    }

    // The stop holds the generation meanwhile and waits for the occurrence.
    [Fact]
    public async Task Stop_DuringAnOpenRelease_WaitsAndKeepsTheReleasedMessage()
    {
        await using var harness = await HarnessAsync();
        var key = await RegisteredAsync(harness);
        await PlanAsync(harness, key);
        await using var release = await harness.Storage.BeginAsync();
        Assert.Single(
            await harness
                .DueIntents()
                .ReleaseAsync(release.Transaction, Scope, Due.AddHours(1), 1, Token)
        );

        var stop = Compete(() => StopAsync(harness, key));
        await harness.WaitUntilBlockedAsync(stop);
        await release.CommitAsync();

        Assert.Equal(new(0, false), await stop.WaitAsync(Bound, Token));
        Assert.Equal(1L, await IntentsAsync(harness, DueIntentState.Released));
        Assert.Equal(1L, await StoppedAsync(harness));
        Assert.Equal(1L, await OutboxAsync(harness));
    }

    private static Task<long> StoppedAsync(RecurrenceHarness<TStore> harness) =>
        harness.CountAsync(
            harness.GenerationTable,
            $"state = {(int)RecurringIntentState.Stopped} AND stopped_at IS NOT NULL"
        );

    // On its own thread, because SQLite's driver blocks the calling one while it waits.
    private static Task<T> Compete<T>(Func<Task<T>> operation) => Task.Run(operation, Token);
}
