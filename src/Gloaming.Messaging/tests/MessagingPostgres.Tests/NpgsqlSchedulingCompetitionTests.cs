using Gloaming.Messaging.StorageAuthoring;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.Postgres.Tests;

// The shared competing operations through plain Npgsql, plus what only a database with row locks can
// keep: a release passes the occurrences another transaction holds, and a cancelled token ends a
// wait for a lock.
public sealed class NpgsqlSchedulingCompetitionTests(PostgreSqlFixture postgres)
    : SchedulingCompetitionBehaviour<BillingStore>
{
    [Fact]
    public async Task Release_BesideAnOpenRelease_TakesOtherOccurrencesWithoutWaiting()
    {
        await using var harness = await HarnessAsync();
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
        await using var harness = await HarnessAsync();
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

    [Fact]
    public async Task Suppression_CancelledWhileWaiting_LeavesTheOccurrenceToTheHoldingRelease()
    {
        await using var harness = await HarnessAsync();
        var key = Occurrence();
        await StageAsync(harness, key, Due);
        await using var release = await harness.Storage.BeginAsync();
        await harness.DueIntents().ReleaseAsync(release.Transaction, Scope, Due, 1, Token);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var suppression = harness.CommitAsync(transaction =>
            harness.DueIntents().SuppressAsync(transaction, key, stop.Token)
        );
        await harness.WaitUntilBlockedAsync(suppression);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            suppression.WaitAsync(Bound, Token)
        );
        await release.CommitAsync();

        Assert.Equal(1L, await IntentsAsync(harness, DueIntentState.Released));
    }

    // The first transaction still holds the set when the wait ends, so only the cancellation can
    // have ended it. The bound just keeps a wait that ignores the token from hanging the suite.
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

    protected override async Task<SchedulingHarness<BillingStore>> HarnessAsync() =>
        await PostgresScheduling.CreateAsync<BillingStore>(postgres);

    // A release that waits after all is cancelled, so it ends before the harness is disposed.
    private static async Task<IReadOnlyList<Guid>> ReleaseWithoutWaitingAsync(
        SchedulingHarness<BillingStore> harness,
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
