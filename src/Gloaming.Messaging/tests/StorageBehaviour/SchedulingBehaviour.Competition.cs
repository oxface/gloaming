namespace Gloaming.Messaging.StorageBehaviour;

// Two operations on one occurrence or set, each in its own transaction. The second waits until the
// first ends and then answers as if it had been called after it.
public abstract partial class SchedulingBehaviour<TStore>
{
    protected static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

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
        await harness.WaitUntilBlockedAsync();
        Assert.False(suppression.IsCompleted);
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
    public async Task BatchSuppression_BesideAnOpenRelease_WaitsAndCancelsTheNextPendingOccurrence()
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
        await harness.WaitUntilBlockedAsync();
        Assert.False(suppression.IsCompleted);
        await release.CommitAsync();

        Assert.Equal(new(1, false), await suppression.WaitAsync(Bound, Token));
        Assert.Equal(1L, await IntentsAsync(harness, DueIntentState.Released));
        Assert.Equal(1L, await IntentsAsync(harness, DueIntentState.Cancelled));
    }

    [Fact]
    public async Task Contributions_FromRacingContributors_AreBothRetainedAndCompleteTheSetOnce()
    {
        await using var harness = await HarnessAsync();
        var key = Set();
        await RegisterAsync(harness, key, Definition());
        await using var first = await harness.Storage.BeginAsync();
        Assert.Equal(
            ContributionResult.Accepted,
            await harness.ContributionSets().AddAsync(first.Transaction, key, "ana", Value(), Token)
        );

        var second = Compete(() => AddAsync(harness, key, "ben"));
        await harness.WaitUntilBlockedAsync();
        Assert.False(second.IsCompleted);
        await first.CommitAsync();

        Assert.Equal(ContributionResult.Completed, await second.WaitAsync(Bound, Token));
        Assert.Equal(2L, await harness.CountAsync(harness.ContributionTable));
        Assert.Equal(1L, await OutboxAsync(harness));
    }

    // The repeat reads its contributor's value only once it holds the set, so it compares with what
    // the first attempt committed instead of failing on the duplicate key.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Contribution_RacingItsOwnContributor_IsADuplicateOnlyForEqualContent(
        bool changed
    )
    {
        await using var harness = await HarnessAsync();
        var key = Set();
        await RegisterAsync(harness, key, Definition());
        await using var first = await harness.Storage.BeginAsync();
        Assert.Equal(
            ContributionResult.Accepted,
            await harness.ContributionSets().AddAsync(first.Transaction, key, "ana", Value(), Token)
        );

        var second = Compete(() =>
            AddAsync(harness, key, "ana", changed ? Value("""{"value":18}""") : Value())
        );
        await harness.WaitUntilBlockedAsync();
        Assert.False(second.IsCompleted);
        await first.CommitAsync();

        if (changed)
            await Assert.ThrowsAsync<ContributionConflictException>(() =>
                second.WaitAsync(Bound, Token)
            );
        else
            Assert.Equal(ContributionResult.Duplicate, await second.WaitAsync(Bound, Token));

        Assert.Equal(1L, await harness.CountAsync(harness.ContributionTable));
        Assert.Equal(1L, await harness.CountAsync(harness.SetTable, "state = 1"));
        Assert.Equal(0L, await OutboxAsync(harness));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LastContributionAndDueTimeout_Competing_CloseTheSetWithOneNotice(
        bool timeoutFirst
    )
    {
        await using var harness = await HarnessAsync();
        var key = Set();
        var definition = Definition();
        await RegisterAsync(harness, key, definition);
        await AddAsync(harness, key, "ana");
        var sets = harness.ContributionSets();
        await using var first = await harness.Storage.BeginAsync();
        if (timeoutFirst)
        {
            Assert.Equal(
                ContributionTimeoutResult.TimedOut,
                await sets.TimeoutAsync(first.Transaction, key, Due, Token)
            );
            var late = Compete(() => AddAsync(harness, key, "ben"));
            await harness.WaitUntilBlockedAsync();
            await first.CommitAsync();
            Assert.Equal(ContributionResult.AlreadyTimedOut, await late.WaitAsync(Bound, Token));
        }
        else
        {
            Assert.Equal(
                ContributionResult.Completed,
                await sets.AddAsync(first.Transaction, key, "ben", Value(), Token)
            );
            var late = Compete(() => TimeoutAsync(harness, key, Due));
            await harness.WaitUntilBlockedAsync();
            await first.CommitAsync();
            Assert.Equal(
                ContributionTimeoutResult.AlreadyCompleted,
                await late.WaitAsync(Bound, Token)
            );
        }

        Assert.Equal(
            timeoutFirst ? definition.Timeout!.Outcome.MessageId : definition.Completion.MessageId,
            Assert.Single(await DispatchAsync(harness)).MessageId
        );
    }

    // On its own thread, because SQLite's driver blocks the calling one while it waits.
    private static Task<T> Compete<T>(Func<Task<T>> operation) => Task.Run(operation, Token);
}
