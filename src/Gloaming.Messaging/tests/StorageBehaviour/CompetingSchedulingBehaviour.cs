namespace Gloaming.Messaging.StorageBehaviour;

// The scheduling behaviours plus what two writers do to each other while both transactions are
// open. Only a database with concurrent writers can run these.
public abstract class CompetingSchedulingBehaviour<TStore> : SchedulingBehaviour<TStore>
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    protected abstract Task<ServerSchedulingHarness<TStore>> ServerHarnessAsync();

    protected sealed override async Task<SchedulingHarness<TStore>> HarnessAsync() =>
        await ServerHarnessAsync();

    [Fact]
    public async Task Release_BesideAnOpenRelease_TakesOtherOccurrencesWithoutWaiting()
    {
        await using var harness = await ServerHarnessAsync();
        List<Guid> staged = [];
        for (int day = 0; day < 4; day++)
            staged.Add((await StageAsync(harness, Occurrence(), Due.AddDays(day))).MessageId);

        await using var first = await harness.Storage.BeginAsync();
        Assert.Equal(
            staged[..2],
            await harness
                .DueIntents()
                .ReleaseAsync(first.Transaction, Scope, Due.AddYears(1), 2, Token)
        );
        Assert.Equal(staged[2..], await ReleaseWithoutWaitingAsync(harness, Due.AddYears(1)));
        await first.CommitAsync();

        Assert.Empty(await ReleaseAsync(harness, Due.AddYears(1)));
        Assert.Equal(4L, await OutboxAsync(harness));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Release_BesideAnOpenSuppression_SkipsItsOccurrenceWithoutWaiting(
        bool suppressionCommits
    )
    {
        await using var harness = await ServerHarnessAsync();
        var key = Occurrence();
        await StageAsync(harness, key, Due);
        await using var suppression = await harness.Storage.BeginAsync();
        Assert.Equal(
            DueIntentSuppression.Suppressed,
            await harness.DueIntents().SuppressAsync(suppression.Transaction, key, Token)
        );

        Assert.Empty(await ReleaseWithoutWaitingAsync(harness, Due));
        if (suppressionCommits)
            await suppression.CommitAsync();
        else
            await suppression.RollbackAsync();

        Assert.Equal(suppressionCommits ? 0 : 1, (await ReleaseAsync(harness, Due)).Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Suppression_OfAnOccurrenceAnOpenReleaseHolds_WaitsAndFollowsItsOutcome(
        bool releaseCommits
    )
    {
        await using var harness = await ServerHarnessAsync();
        var key = Occurrence();
        await StageAsync(harness, key, Due);
        await using var release = await harness.Storage.BeginAsync();
        Assert.Single(
            await harness.DueIntents().ReleaseAsync(release.Transaction, Scope, Due, 1, Token)
        );

        var suppression = SuppressAsync(harness, key);
        await harness.WaitForBlockedSessionAsync();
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
        await using var harness = await ServerHarnessAsync();
        var schedule = Guid.NewGuid();
        for (int day = 0; day < 2; day++)
            await StageAsync(harness, Occurrence(schedule: schedule), Due.AddDays(day));

        await using var release = await harness.Storage.BeginAsync();
        Assert.Single(
            await harness.DueIntents().ReleaseAsync(release.Transaction, Scope, Due, 1, Token)
        );
        var suppression = harness.CommitAsync(transaction =>
            harness.DueIntents().SuppressPendingAsync(transaction, Scope, schedule, 1, Token)
        );
        await harness.WaitForBlockedSessionAsync();
        Assert.False(suppression.IsCompleted);
        await release.CommitAsync();

        Assert.Equal(new(1, false), await suppression.WaitAsync(Bound, Token));
        Assert.Equal(1L, await IntentsAsync(harness, DueIntentState.Released));
        Assert.Equal(1L, await IntentsAsync(harness, DueIntentState.Cancelled));
    }

    [Fact]
    public async Task Suppression_CancelledWhileWaiting_LeavesTheOccurrenceToTheHoldingRelease()
    {
        await using var harness = await ServerHarnessAsync();
        var key = Occurrence();
        await StageAsync(harness, key, Due);
        await using var release = await harness.Storage.BeginAsync();
        await harness.DueIntents().ReleaseAsync(release.Transaction, Scope, Due, 1, Token);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var suppression = harness.CommitAsync(transaction =>
            harness.DueIntents().SuppressAsync(transaction, key, stop.Token)
        );
        await harness.WaitForBlockedSessionAsync();
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            suppression.WaitAsync(Bound, Token)
        );
        await release.CommitAsync();

        Assert.Equal(1L, await IntentsAsync(harness, DueIntentState.Released));
    }

    [Fact]
    public async Task Contributions_FromRacingContributors_AreBothRetainedAndCompleteTheSetOnce()
    {
        await using var harness = await ServerHarnessAsync();
        var key = Set();
        await RegisterAsync(harness, key, Definition());
        await using var first = await harness.Storage.BeginAsync();
        Assert.Equal(
            ContributionResult.Accepted,
            await harness.ContributionSets().AddAsync(first.Transaction, key, "ana", Value(), Token)
        );

        var second = AddAsync(harness, key, "ben");
        await harness.WaitForBlockedSessionAsync();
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
        await using var harness = await ServerHarnessAsync();
        var key = Set();
        await RegisterAsync(harness, key, Definition());
        await using var first = await harness.Storage.BeginAsync();
        Assert.Equal(
            ContributionResult.Accepted,
            await harness.ContributionSets().AddAsync(first.Transaction, key, "ana", Value(), Token)
        );

        var second = AddAsync(harness, key, "ana", changed ? Value("""{"value":18}""") : Value());
        await harness.WaitForBlockedSessionAsync();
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

    // The first transaction still holds the set when the wait ends, so only the cancellation can
    // have ended it. The bound just keeps a wait that ignores the token from hanging the suite.
    [Fact]
    public async Task Contribution_CancelledWhileItWaitsForTheSet_AddsNothingAndCanBeRepeated()
    {
        await using var harness = await ServerHarnessAsync();
        var key = Set();
        await RegisterAsync(harness, key, Definition());
        await using var first = await harness.Storage.BeginAsync();
        await harness.ContributionSets().AddAsync(first.Transaction, key, "ana", Value(), Token);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var waiting = harness.CommitAsync(transaction =>
            harness.ContributionSets().AddAsync(transaction, key, "ben", Value(), stop.Token)
        );
        await harness.WaitForBlockedSessionAsync();
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            waiting.WaitAsync(Bound, Token)
        );
        await first.CommitAsync();

        Assert.Equal(1L, await harness.CountAsync(harness.ContributionTable));
        Assert.Equal(1L, await harness.CountAsync(harness.SetTable, "state = 1"));
        Assert.Equal(ContributionResult.Completed, await AddAsync(harness, key, "ben"));
        Assert.Equal(1L, await OutboxAsync(harness));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LastContributionAndDueTimeout_Competing_CloseTheSetWithOneNotice(
        bool timeoutFirst
    )
    {
        await using var harness = await ServerHarnessAsync();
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
            var late = AddAsync(harness, key, "ben");
            await harness.WaitForBlockedSessionAsync();
            await first.CommitAsync();
            Assert.Equal(ContributionResult.AlreadyTimedOut, await late.WaitAsync(Bound, Token));
        }
        else
        {
            Assert.Equal(
                ContributionResult.Completed,
                await sets.AddAsync(first.Transaction, key, "ben", Value(), Token)
            );
            var late = TimeoutAsync(harness, key, Due);
            await harness.WaitForBlockedSessionAsync();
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

    // A release that waits after all is cancelled, so it ends before the harness is disposed.
    private static async Task<IReadOnlyList<Guid>> ReleaseWithoutWaitingAsync(
        SchedulingHarness<TStore> harness,
        DateTimeOffset cutoff
    )
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(Token);
        bounded.CancelAfter(Bound);
        return await harness.CommitAsync(transaction =>
            harness.DueIntents().ReleaseAsync(transaction, Scope, cutoff, 100, bounded.Token)
        );
    }
}
