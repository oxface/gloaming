using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.StorageBehaviour;

// What only a database with row locks can keep: sets that don't wait for each other, and a cancelled
// token that ends a wait for a lock.
public abstract class ServerContributionCompetitionBehaviour<TStore>
    : ContributionCompetitionBehaviour<TStore>
{
    // The held sets are the next keys on both sides of the one that is used, in every database's order
    // of these IDs. Their holders have closed one and registered the other. A call that waits after all is
    // cancelled, so it ends before the harness is disposed.
    [Fact]
    public async Task Operations_BesideOpenOnesOnTheNeighbouringSets_DoNotWait()
    {
        await using var harness = await HarnessAsync();
        var work = Guid.NewGuid();
        ContributionSetKey[] keys =
        [
            .. Enumerable
                .Range(1, 4)
                .Select(number => new ContributionSetKey(
                    Scope,
                    work,
                    new($"00000000-0000-0000-0000-00000000000{number}")
                )),
        ];
        var (before, used, after, last) = (keys[0], keys[1], keys[2], keys[3]);
        foreach (var key in new[] { before, used })
        {
            await RegisterAsync(harness, key, Definition());
            await AddAsync(harness, key, "ana");
        }

        var sets = harness.ContributionSets();
        await using var closing = await harness.Storage.BeginAsync();
        Assert.Equal(
            ContributionResult.Completed,
            await sets.AddAsync(closing.Transaction, before, "ben", Value(), Token)
        );
        await using var registering = await harness.Storage.BeginAsync();
        await sets.RegisterAsync(registering.Transaction, after, Definition(), Token);
        await sets.AddAsync(registering.Transaction, after, "ana", Value(), Token);

        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(Token);
        bounded.CancelAfter(Bound);
        await harness.CommitAsync(async transaction =>
        {
            Assert.Equal(ContributionResult.Duplicate, await AddHereAsync(used, "ana"));
            Assert.Equal(ContributionResult.Completed, await AddHereAsync(used, "ben"));
            await sets.RegisterAsync(transaction, last, Definition(), bounded.Token);
            Assert.Equal(ContributionResult.Accepted, await AddHereAsync(last, "ana"));
            Assert.Equal(
                ContributionTimeoutResult.TimedOut,
                await sets.TimeoutAsync(transaction, last, Due, bounded.Token)
            );

            Task<ContributionResult> AddHereAsync(ContributionSetKey key, string contributor) =>
                sets.AddAsync(transaction, key, contributor, Value(), bounded.Token);
        });
    }

    // The first transaction still holds the set when the wait ends.
    [Fact]
    public async Task Contribution_CancelledWhileItWaitsForTheSet_AddsNothingAndCanBeRepeated()
    {
        await using var harness = await HarnessAsync();
        var key = Set();
        await RegisterAsync(harness, key, Definition());
        await using var first = await harness.Storage.BeginAsync();
        await harness.ContributionSets().AddAsync(first.Transaction, key, "ana", Value(), Token);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var waiting = harness.CommitAsync(transaction =>
            harness.ContributionSets().AddAsync(transaction, key, "ben", Value(), stop.Token)
        );
        await harness.WaitUntilBlockedAsync(waiting);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CancelledWait.CancelAsync(waiting, stop)
        );
        await first.CommitAsync();

        Assert.Equal(1L, await harness.CountAsync(harness.ContributionTable));
        Assert.Equal(1L, await harness.CountAsync(harness.SetTable, "state = 1"));
        Assert.Equal(ContributionResult.Completed, await AddAsync(harness, key, "ben"));
        Assert.Equal(1L, await OutboxAsync(harness));
    }
}
