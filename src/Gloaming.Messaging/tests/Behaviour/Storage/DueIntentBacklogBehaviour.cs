namespace Gloaming.Messaging.StorageBehaviour;

// The due intents that no release has taken, by scope, at one database time.
public abstract class DueIntentBacklogBehaviour<TStore> : DueIntentSuite<TStore>
{
    // A fresh database with the outbox and due-intent tables.
    protected abstract Task<DueIntentHarness<TStore>> HarnessAsync();

    // Due instants keep their whole microseconds. Released and suppressed occurrences are due earlier
    // than the pending ones and are not counted, and a scope that has no others is left out. Keys that
    // differ only in case are two scopes.
    [Fact]
    public async Task DueIntentBacklog_OccurrencesInEveryState_AreCountedForEachScopeAtOneTime()
    {
        await using var harness = await HarnessAsync();
        var now = await harness.Storage.DatabaseNowAsync();
        var past = Due.AddYears(-10).AddMicroseconds(1);
        var future = now.AddYears(10);
        future = future.AddTicks(-(future.Ticks % TimeSpan.TicksPerMicrosecond));
        foreach (string scope in new[] { "billing", "closed" })
        {
            await StageAsync(harness, Occurrence(scope), past.AddDays(-2));
            Assert.Single(await ReleaseAsync(harness, past.AddDays(-2), scope: scope));
            var suppressed = Occurrence(scope);
            await StageAsync(harness, suppressed, past.AddDays(-1));
            await SuppressAsync(harness, suppressed);
        }

        await StageAsync(harness, Occurrence("billing"), future);
        await StageAsync(harness, Occurrence("billing"), past.AddDays(1));
        await StageAsync(harness, Occurrence("billing"), past);
        await StageAsync(harness, Occurrence("BILLING"), future.AddDays(1));
        await StageAsync(harness, Occurrence("BILLING"), future);

        var backlog = await harness.CommitAsync(tx => harness.BacklogAsync(tx));

        Assert.Equal(TimeSpan.Zero, backlog.ObservedAt.Offset);
        Assert.InRange(
            backlog.ObservedAt,
            now.AddMilliseconds(-1),
            await harness.Storage.DatabaseNowAsync()
        );
        Assert.Equal([new("BILLING", 2, 0, future), new("billing", 3, 2, past)], backlog.Scopes);
        Assert.All(backlog.Scopes, scope => Assert.Equal(TimeSpan.Zero, scope.OldestDueAt.Offset));
    }

    [Fact]
    public async Task DueIntentBacklog_OfATableWithoutPendingOccurrences_IsAnObservedEmptySnapshot()
    {
        await using var harness = await HarnessAsync();
        var before = await harness.Storage.DatabaseNowAsync();

        var backlog = await harness.CommitAsync(tx => harness.BacklogAsync(tx));

        Assert.Empty(backlog.Scopes);
        Assert.InRange(
            backlog.ObservedAt,
            before.AddMilliseconds(-1),
            await harness.Storage.DatabaseNowAsync()
        );
    }
}
