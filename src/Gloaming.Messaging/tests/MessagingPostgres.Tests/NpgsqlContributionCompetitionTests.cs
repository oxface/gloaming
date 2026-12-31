using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.Postgres.Tests;

// The shared competing contributions through plain Npgsql, plus a wait for a set that the caller
// cancels.
public sealed class NpgsqlContributionCompetitionTests(PostgreSqlFixture postgres)
    : ContributionCompetitionBehaviour<BillingStore>
{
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

    protected override async Task<SchedulingHarness<BillingStore>> HarnessAsync() =>
        await PostgresScheduling.CreateAsync<BillingStore>(postgres);
}
