namespace Gloaming.Messaging.StorageBehaviour;

// What an inbox still has to process, by subscription, at one database time.
public abstract class InboxBacklogBehaviour<TStore> : StorageSuite<TStore>
{
    private const string DeadLettered =
        "failure_count = 1, failures_since_redrive = 1, last_failed_at = @at, last_failure_code = 'review', dead_lettered_at = @at";

    // A fresh database with the outbox, inbox and invoices tables.
    protected abstract Task<StorageHarness<TStore>> HarnessAsync();

    // Every age is taken from the one ObservedAt. A delayed delivery waits without being overdue, and
    // counts for the age. Two producers share a subscription, keys that differ only in case do not, and
    // a subscription whose work is all processed is left out.
    [Fact]
    public async Task InboxBacklog_DeliveriesInEveryState_AreCountedForEachSubscriptionAtOneTime()
    {
        await using var harness = await HarnessAsync();
        var now = await harness.DatabaseNowAsync();
        // Whole milliseconds, which every database's time column holds.
        now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMillisecond));
        var later = now.AddHours(1);
        await ReceiveAsync("BILLING", Incoming(), "received_at = @at", now.AddMinutes(-3));
        var delayed = Incoming();
        await ReceiveAsync("billing", delayed, "received_at = @at", now.AddMinutes(-20));
        await SetAsync(delayed, "available_at = @at", later);
        await ReceiveAsync("billing", Incoming(), "received_at = @at", now.AddMinutes(-10));
        await ReceiveAsync("billing", Incoming("returns"), "received_at = @at", now.AddMinutes(-5));
        await ReceiveAsync("billing", Incoming(), DeadLettered, now);
        await ReceiveAsync("billing", Incoming(), "processed_at = @at", now);
        await ReceiveAsync("done", Incoming(), "processed_at = @at", now);
        var waiting = Incoming();
        await ReceiveAsync("retrying", waiting, "received_at = @at", now.AddMinutes(-7));
        await SetAsync(waiting, "available_at = @at", later);
        await ReceiveAsync("stopped", Incoming(), DeadLettered, now);
        await ReceiveAsync("stopped", Incoming("returns"), DeadLettered, now);

        var backlog = await ReadAsync(harness, tx => harness.InboxBacklogAsync(tx));

        Assert.Equal(TimeSpan.Zero, backlog.ObservedAt.Offset);
        Assert.InRange(backlog.ObservedAt, now, await harness.DatabaseNowAsync());
        Assert.Equal(
            [
                new("BILLING", 1, 1, 0, Age(3)),
                new("billing", 3, 2, 1, Age(20)),
                new("retrying", 1, 0, 0, Age(7)),
                new("stopped", 0, 0, 2, null),
            ],
            backlog.Subscriptions
        );

        TimeSpan Age(int minutes) => backlog.ObservedAt - now.AddMinutes(-minutes);

        async Task ReceiveAsync(
            string subscription,
            IncomingMessage message,
            string assignments,
            DateTimeOffset at
        )
        {
            await ReceiveCommittedAsync(harness, message, subscription);
            await SetAsync(message, assignments, at);
        }

        Task SetAsync(IncomingMessage message, string assignments, DateTimeOffset at) =>
            harness.SetAsync(harness.InboxTable, message.MessageId, assignments, at);
    }

    [Fact]
    public async Task InboxBacklog_OfAnInboxWithoutWork_IsAnObservedEmptySnapshot()
    {
        await using var harness = await HarnessAsync();
        var before = await harness.DatabaseNowAsync();

        var backlog = await ReadAsync(harness, tx => harness.InboxBacklogAsync(tx));

        Assert.Empty(backlog.Subscriptions);
        Assert.InRange(
            backlog.ObservedAt,
            before.AddMilliseconds(-1),
            await harness.DatabaseNowAsync()
        );
    }

    [Fact]
    public async Task InboxBacklog_InAWritersTransaction_CountsItsUncommittedDeliveries()
    {
        await using var harness = await HarnessAsync();
        await using (var writer = await harness.BeginAsync())
        {
            await harness.Inbox.ReceiveAsync(writer.Transaction, Subscription, Incoming(), Token);

            var inside = await harness.InboxBacklogAsync(writer.Transaction);

            Assert.Equal(1, Assert.Single(inside.Subscriptions).Waiting);
            await writer.RollbackAsync();
        }

        Assert.Empty((await ReadAsync(harness, tx => harness.InboxBacklogAsync(tx))).Subscriptions);
    }
}
