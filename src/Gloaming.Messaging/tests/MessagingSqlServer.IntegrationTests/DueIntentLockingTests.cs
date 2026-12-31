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

    // The marking of a released occurrence changes its row and its entry in ix_pending, and would wait
    // for a reader of either, with the message copied already.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Release_BesideAReaderThatHoldsAnOccurrence_PassesItWithoutWaiting(
        bool readCommittedSnapshot,
        bool onlyItsEntry
    )
    {
        await using var harness = await HarnessAsync(readCommittedSnapshot);
        var schedule = Guid.NewGuid();
        var held = await StageAsync(harness, new(Scope, schedule, Id(1)), Due);
        var free = await StageAsync(harness, new(Scope, schedule, Id(2)), Due);
        await using var reader = await harness.Storage.BeginAsync();
        await harness.HoldAsync(
            reader,
            onlyItsEntry ? "ix_pending" : "[pk_due)intents]",
            $"scope_key = N'{Scope}' AND due_at <= '2031-01-01' AND schedule_id = '{schedule}' AND occurrence_id = '{Id(1)}' AND state = 1"
        );

        await using (var release = await harness.BeginBoundedAsync())
        {
            Assert.Equal(
                [free.MessageId],
                await harness.DueIntents().ReleaseAsync(release.Transaction, Scope, Due, 10, Token)
            );
            // The row is locked before the entry, and stays locked when the entry is held.
            await harness.AssertLocksAsync(
                release,
                (PrimaryKey, onlyItsEntry ? 2 : 1),
                ("ix_pending", 1),
                ("ix_closed", 1)
            );
            await release.CommitAsync();
        }

        await reader.CommitAsync();
        Assert.Equal([held.MessageId], await ReleaseAsync(harness, Due));
        Assert.Equal(2L, await OutboxAsync(harness));
    }

    // A plain read with the snapshot off keeps the entry in ix_pending while it waits for the row. The
    // release has locked its occurrence and waits before it marks it, for an enqueue of the same
    // message ID.
    [Fact]
    public async Task Release_BesideAPlainReadThroughThePendingIndex_FinishesWithoutADeadlock()
    {
        await using var harness = await HarnessAsync(readCommittedSnapshot: false);
        var released = await StageAsync(harness, Occurrence(), Due);
        await using var enqueue = await harness.Storage.BeginAsync();
        await harness.Storage.Outbox.EnqueueAsync(enqueue.Transaction, released, Token);
        await using var release = await harness.Storage.BeginAsync();
        var releasing = harness
            .DueIntents()
            .ReleaseAsync(release.Transaction, Scope, Due, 1, Token);
        await harness.WaitUntilBlockedAsync(release);
        await using var reader = await harness.Storage.BeginAsync();
        var reading = harness.ExecuteAsync(
            $"""
            DECLARE @name nvarchar(max);
            SELECT @name = message_name FROM {harness.DueIntentTable} WITH (FORCESEEK, INDEX(ix_pending))
            WHERE scope_key = N'{Scope}' AND due_at <= '2031-01-01' AND state = 1
            """,
            reader
        );
        await harness.WaitUntilBlockedAsync(reader);

        await enqueue.RollbackAsync();
        Assert.Equal([released.MessageId], await releasing.WaitAsync(Bound, Token));
        await release.CommitAsync();
        await reading.WaitAsync(Bound, Token);
    }

    // The claim can't lock the entry that the marking adds to ix_closed, so the marking can still wait
    // for a reader that holds its range. The copies must not stay in the outbox: a later release would
    // copy them again.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Release_WhoseMarkingFails_LeavesNoMessageInACommittedTransaction(
        bool readCommittedSnapshot
    )
    {
        await using var harness = await HarnessAsync(readCommittedSnapshot);
        await using var reader = await HoldClosedRangeAsync(harness);

        await using (var release = await harness.Storage.BeginAsync())
        {
            await harness.ExecuteAsync("SET LOCK_TIMEOUT 0", release);
            var failure = await Assert.ThrowsAsync<SqlException>(() =>
                harness.DueIntents().ReleaseAsync(release.Transaction, Scope, Due, 10, Token)
            );
            Assert.Equal(1222, failure.Number);
            await release.CommitAsync();
        }

        await AssertReleasesOnceAsync(harness, reader);
    }

    // SQL Server doesn't run the rest of a cancelled command, so here the caller has to roll back.
    [Fact]
    public async Task Release_CancelledWhileItMarks_LeavesNoMessageAfterTheCallersRollback()
    {
        await using var harness = await HarnessAsync(readCommittedSnapshot: true);
        await using var reader = await HoldClosedRangeAsync(harness);

        await using (var release = await harness.Storage.BeginAsync())
        {
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var releasing = harness
                .DueIntents()
                .ReleaseAsync(release.Transaction, Scope, Due, 10, caller.Token);
            await harness.WaitUntilBlockedAsync(release);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                CancelledWait.CancelAsync(releasing, caller)
            );
            await release.RollbackAsync();
        }

        await AssertReleasesOnceAsync(harness, reader);
    }

    // With the snapshot off, the look for more work waits for every held row that it reads, and
    // ix_pending has those of all schedules together.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BatchSuppression_BesideAnOpenWriteToAnotherSchedule_ReportsMoreWorkWithoutWaiting(
        bool staging
    )
    {
        await using var harness = await HarnessAsync(readCommittedSnapshot: false);
        var schedule = Guid.NewGuid();
        for (int day = 1; day <= 2; day++)
            await StageAsync(harness, Occurrence(schedule: schedule), Due.AddDays(day));
        var other = Occurrence();
        if (!staging)
            await StageAsync(harness, other, Due);

        await using var writer = await harness.Storage.BeginAsync();
        if (staging)
            await harness.DueIntents().StageAsync(writer.Transaction, other, Due, Message(), Token);
        else
            Assert.Single(
                await harness.DueIntents().ReleaseAsync(writer.Transaction, Scope, Due, 1, Token)
            );

        await using var suppression = await harness.BeginBoundedAsync();
        Assert.Equal(
            new(1, true),
            await harness
                .DueIntents()
                .SuppressPendingAsync(suppression.Transaction, Scope, schedule, 1, Token)
        );
    }

    // SQL Server would lock whole pages of a nearly empty outbox for a copy of some hundred messages,
    // the page that every new message goes to included.
    [Fact]
    public async Task Release_OfManyOccurrencesIntoAnEmptyOutbox_DoesNotBlockAnEnqueue()
    {
        const int count = 1000;
        await using var harness = await HarnessAsync(readCommittedSnapshot: true);
        await harness.ExecuteAsync(
            $"""
            INSERT INTO {harness.DueIntentTable} (scope_key, schedule_id, occurrence_id, due_at, state, message_id, route_key, message_name, schema_version, payload)
            SELECT TOP ({count}) N'{Scope}', NEWID(), NEWID(), '2020-01-01', 1, NEWID(), N'route', N'name', 1, N'1'
            FROM sys.all_objects
            """
        );
        await using var release = await harness.Storage.BeginAsync();
        Assert.Equal(
            count,
            (
                await harness
                    .DueIntents()
                    .ReleaseAsync(release.Transaction, Scope, Due, count, Token)
            ).Count
        );

        await using var enqueue = await harness.Storage.BeginAsync();
        await harness.ExecuteAsync("SET LOCK_TIMEOUT 0", enqueue);
        await harness.Storage.Outbox.EnqueueAsync(enqueue.Transaction, Message(), Token);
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

    // Stages one due occurrence. The returned transaction holds the range of ix_closed into which its
    // marking adds an entry.
    private static async Task<StorageTransaction> HoldClosedRangeAsync(
        SqlServerScheduling.Harness<BillingStore> harness
    )
    {
        await StageAsync(harness, Occurrence(), Due);
        var reader = await harness.Storage.BeginAsync();
        await harness.ExecuteAsync(
            $"""
            DECLARE @count int;
            SELECT @count = COUNT(*) FROM {harness.DueIntentTable} WITH (HOLDLOCK, ROWLOCK, FORCESEEK, INDEX(ix_closed))
            WHERE scope_key = N'{Scope}' AND closed_at >= '2001-01-01'
            """,
            reader
        );
        return reader;
    }

    // The failed release left the occurrence pending and no message, so the next one succeeds.
    private static async Task AssertReleasesOnceAsync(
        SqlServerScheduling.Harness<BillingStore> harness,
        StorageTransaction reader
    )
    {
        Assert.Equal(1L, await IntentsAsync(harness, DueIntentState.Pending));
        Assert.Equal(0L, await OutboxAsync(harness));

        await reader.CommitAsync();
        Assert.Single(await ReleaseAsync(harness, Due));
        Assert.Equal(1L, await OutboxAsync(harness));
    }

    // SQL Server orders these IDs as their numbers.
    private static Guid Id(int number) => new($"00000000-0000-0000-0000-{number:d12}");

    private Task<SqlServerScheduling.Harness<BillingStore>> HarnessAsync(
        bool readCommittedSnapshot
    ) => SqlServerScheduling.CreateAsync<BillingStore>(sqlServer, readCommittedSnapshot);
}
