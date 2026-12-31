using Gloaming.Messaging.StorageAuthoring;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// What a release and a batch suppression lock in SQL Server's several indexes of one row, beside the
// shared competing operations.
public sealed class DueIntentLockingTests(SqlServerFixture sqlServer) : DueIntentSuite<BillingStore>
{
    private const string PrimaryKey = "pk_due)intents";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    // The release has locked its occurrence and waits before it marks it, for an enqueue of the same
    // message ID. The suppression meets the other occurrence first, by its key, and then waits for
    // the release. A suppression that held an entry of the released occurrence meanwhile, or a
    // release that read more than its own occurrence, would deadlock here.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BatchSuppression_WaitingForAReleaseThatHasYetToMarkItsBatch_TakesTheNextOccurrenceWithoutADeadlock(
        bool readCommittedSnapshot
    )
    {
        await using var harness = await HarnessAsync(readCommittedSnapshot);
        var schedule = Guid.NewGuid();
        await StageAsync(harness, new(Scope, schedule, Id(1)), Due.AddDays(1));
        var released = await StageAsync(harness, new(Scope, schedule, Id(2)), Due);

        await using var enqueue = await harness.Storage.BeginAsync();
        await harness.Storage.Outbox.EnqueueAsync(enqueue.Transaction, released, Token);
        await using var release = await harness.Storage.BeginAsync();
        var releasing = harness
            .DueIntents()
            .ReleaseAsync(release.Transaction, Scope, Due, 1, Token);
        await harness.WaitUntilBlockedAsync(release);
        await using var suppression = await harness.Storage.BeginAsync();
        var suppressing = harness
            .DueIntents()
            .SuppressPendingAsync(suppression.Transaction, Scope, schedule, 1, Token);
        await harness.WaitUntilBlockedAsync(suppression);

        await enqueue.RollbackAsync();
        Assert.Equal([released.MessageId], await releasing.WaitAsync(Bound, Token));
        await release.CommitAsync();
        Assert.Equal(new(1, false), await suppressing.WaitAsync(Bound, Token));
        await suppression.CommitAsync();

        Assert.Equal(1L, await IntentsAsync(harness, DueIntentState.Released));
        Assert.Equal(1L, await IntentsAsync(harness, DueIntentState.Suppressed));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Release_BesideAnOpenBatchSuppression_TakesOtherSchedulesWithoutWaiting(
        bool readCommittedSnapshot
    )
    {
        await using var harness = await HarnessAsync(readCommittedSnapshot);
        var schedule = Guid.NewGuid();
        for (int day = 0; day < 3; day++)
            await StageAsync(harness, Occurrence(schedule: schedule), Due.AddDays(-day));
        var other = await StageAsync(harness, Occurrence(), Due);

        await using var suppression = await harness.BeginBoundedAsync();
        Assert.Equal(
            new(1, true),
            await harness
                .DueIntents()
                .SuppressPendingAsync(suppression.Transaction, Scope, schedule, 1, Token)
        );
        await using var release = await harness.BeginBoundedAsync();
        Assert.Equal(
            [other.MessageId],
            await harness.DueIntents().ReleaseAsync(release.Transaction, Scope, Due, 10, Token)
        );
        await harness.AssertLocksAsync(
            release,
            (PrimaryKey, 1),
            ("ix_pending", 1),
            ("ix_closed", 1)
        );
        await release.CommitAsync();
        await suppression.CommitAsync();

        // The two that the suppression locked and left pending.
        Assert.Equal(2, (await ReleaseAsync(harness, Due)).Count);
    }

    // SQL Server ends the statement and not the transaction. A caller that commits all the same must
    // not lose a message: marked as released, and never copied.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Release_WhoseCopyFails_LeavesItsOccurrencesPendingInACommittedTransaction(
        bool enqueueCommits
    )
    {
        await using var harness = await HarnessAsync(readCommittedSnapshot: true);
        var duplicate = await StageAsync(harness, Occurrence(), Due);
        await StageAsync(harness, Occurrence(), Due);
        await using var enqueue = await harness.Storage.BeginAsync();
        await harness.Storage.Outbox.EnqueueAsync(enqueue.Transaction, duplicate, Token);
        if (enqueueCommits)
            await enqueue.CommitAsync();

        await using (var release = await harness.Storage.BeginAsync())
        {
            await harness.ExecuteAsync("SET LOCK_TIMEOUT 0", release);
            var failure = await Assert.ThrowsAsync<SqlException>(() =>
                harness.DueIntents().ReleaseAsync(release.Transaction, Scope, Due, 10, Token)
            );
            // A row with the same key, or the wait for one.
            Assert.Equal(enqueueCommits ? 2627 : 1222, failure.Number);
            await release.CommitAsync();
        }

        if (!enqueueCommits)
            await enqueue.RollbackAsync();
        Assert.Equal(2L, await IntentsAsync(harness, DueIntentState.Pending));
        Assert.Equal(enqueueCommits ? 1L : 0L, await OutboxAsync(harness));
    }

    // One statement copies them all, and would give them all one time.
    [Fact]
    public async Task Release_OfManyOccurrences_IsDispatchedInDueOrder()
    {
        const int count = 200;
        await using var harness = await HarnessAsync(readCommittedSnapshot: true);
        var intents = harness.DueIntents();
        var staged = Enumerable
            .Range(0, count)
            .Select(index => (Message: Message(), DueAt: Due.AddSeconds(index)))
            .ToArray();
        await harness.CommitAsync(async transaction =>
        {
            foreach (var (message, dueAt) in staged.Reverse())
                await intents.StageAsync(transaction, Occurrence(), dueAt, message, Token);
        });
        var expected = staged.Select(each => each.Message.MessageId).ToArray();

        Assert.Equal(expected, await ReleaseAsync(harness, Due.AddDays(1), maxCount: count));

        Assert.Equal(expected, (await DispatchAsync(harness)).Select(message => message.MessageId));
    }

    // SQL Server orders these IDs as their numbers.
    private static Guid Id(int number) => new($"00000000-0000-0000-0000-{number:d12}");

    private Task<SqlServerScheduling.Harness<BillingStore>> HarnessAsync(
        bool readCommittedSnapshot
    ) => SqlServerScheduling.CreateAsync<BillingStore>(sqlServer, readCommittedSnapshot);
}
