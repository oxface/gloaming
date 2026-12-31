using Gloaming.Messaging.StorageAuthoring;

namespace Gloaming.Messaging.StorageBehaviour;

// Two operations on one occurrence, each in its own transaction. The second waits until the first
// ends and then answers as if it had been called after it.
public abstract class DueIntentCompetitionBehaviour<TStore> : DueIntentSuite<TStore>
{
    protected static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    // A fresh database with the outbox and due-intent tables.
    protected abstract Task<DueIntentHarness<TStore>> HarnessAsync();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Suppression_OfAnOccurrenceAnOpenReleaseHolds_WaitsAndFollowsItsOutcome(
        bool releaseCommits
    )
    {
        await using var harness = await HarnessAsync();
        var key = Occurrence();
        await StageAsync(harness, key, Due);
        await using var release = await harness.Storage.BeginAsync();
        Assert.Single(
            await harness.DueIntents().ReleaseAsync(release.Transaction, Scope, Due, 1, Token)
        );

        var suppression = Compete(() => SuppressAsync(harness, key));
        await harness.WaitUntilBlockedAsync(suppression);
        if (releaseCommits)
            await release.CommitAsync();
        else
            await release.RollbackAsync();

        Assert.Equal(
            releaseCommits ? DueIntentSuppression.AlreadyReleased : DueIntentSuppression.Suppressed,
            await suppression.WaitAsync(Bound, Token)
        );
        Assert.Equal(releaseCommits ? 1L : 0L, await OutboxAsync(harness));
    }

    // The waited-for occurrence is gone when the lock arrives, so the batch takes the next one and
    // reports what is really left.
    [Fact]
    public async Task BatchSuppression_BesideAnOpenRelease_WaitsAndSuppressesTheNextPendingOccurrence()
    {
        await using var harness = await HarnessAsync();
        var schedule = Guid.NewGuid();
        for (int day = 0; day < 2; day++)
            await StageAsync(harness, Occurrence(schedule: schedule), Due.AddDays(day));

        await using var release = await harness.Storage.BeginAsync();
        Assert.Single(
            await harness.DueIntents().ReleaseAsync(release.Transaction, Scope, Due, 1, Token)
        );
        var suppression = Compete(() =>
            harness.CommitAsync(transaction =>
                harness.DueIntents().SuppressPendingAsync(transaction, Scope, schedule, 1, Token)
            )
        );
        await harness.WaitUntilBlockedAsync(suppression);
        await release.CommitAsync();

        Assert.Equal(new(1, false), await suppression.WaitAsync(Bound, Token));
        Assert.Equal(1L, await IntentsAsync(harness, DueIntentState.Released));
        Assert.Equal(1L, await IntentsAsync(harness, DueIntentState.Suppressed));
    }

    // On its own thread, because SQLite's driver blocks the calling one while it waits.
    private static Task<T> Compete<T>(Func<Task<T>> operation) => Task.Run(operation, Token);
}
