namespace Gloaming.Messaging.StorageBehaviour;

// Two operations on one contribution set, each in its own transaction. The second waits until the
// first ends and then answers as if it had been called after it.
public abstract class ContributionCompetitionBehaviour<TStore> : SchedulingSuite<TStore>
{
    protected static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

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
        await harness.WaitUntilBlockedAsync(second);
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
        await harness.WaitUntilBlockedAsync(second);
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
            await harness.WaitUntilBlockedAsync(late);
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
            await harness.WaitUntilBlockedAsync(late);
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
