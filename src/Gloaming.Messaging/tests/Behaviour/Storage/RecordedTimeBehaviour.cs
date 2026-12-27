namespace Gloaming.Messaging.StorageBehaviour;

// One operation happens at one time: the times it stores are equal, or apart by exactly the delay
// it adds. A database that reads its clock at each reference in a statement can break this.
public abstract class RecordedTimeBehaviour<TStore> : StorageSuite<TStore>
{
    // Whole milliseconds, which every database's time column holds.
    private static readonly TimeSpan Delay = new(1, 2, 3, 4, 567);

    // A fresh database with the outbox, inbox and invoices tables.
    protected abstract Task<StorageHarness<TStore>> HarnessAsync();

    [Fact]
    public async Task OutboxRetry_Recorded_IsDueExactlyTheDelayAfterTheFailure()
    {
        await using var harness = await HarnessAsync();
        var message = Message();
        await EnqueueCommittedAsync(harness, message);
        var dispatcher = harness.Dispatcher(
            new RecordingPublisher { Failing = true },
            new OutboxPolicy<TStore>(_ => new FailureDecision.RetryAfter(Delay, "billing.later"))
        );

        Assert.Equal(
            OutboxDispatchResult.FailureRecorded,
            await dispatcher.DispatchNextAsync(await harness.DispatchConnectionAsync(), Token)
        );

        var row = await RowAsync(
            harness,
            harness.OutboxTable,
            message.MessageId,
            "last_failed_at, available_at"
        );
        Assert.Equal(Delay, Time(row[1]) - Time(row[0]));
    }

    [Fact]
    public async Task OutboxDeadLetterAndRedrive_Recorded_EachStoreOneTime()
    {
        await using var harness = await HarnessAsync();
        var message = Message();
        await EnqueueCommittedAsync(harness, message);
        var dispatcher = harness.Dispatcher(
            new RecordingPublisher { Failing = true },
            new OutboxPolicy<TStore>("billing.stopped")
        );

        Assert.Equal(
            OutboxDispatchResult.FailureRecorded,
            await dispatcher.DispatchNextAsync(await harness.DispatchConnectionAsync(), Token)
        );
        var stopped = await RowAsync(
            harness,
            harness.OutboxTable,
            message.MessageId,
            "last_failed_at, dead_lettered_at, revision"
        );
        Assert.Equal(Time(stopped[0]), Time(stopped[1]));

        Assert.Equal(
            DeadLetterRedriveResult.Redriven,
            await ReadAsync(harness, transaction =>
                harness.OutboxDeadLetters.RedriveAsync(
                    transaction,
                    Route,
                    message.MessageId,
                    (long)stopped[2],
                    Token
                )
            )
        );
        var redriven = await RowAsync(
            harness,
            harness.OutboxTable,
            message.MessageId,
            "last_redriven_at, available_at"
        );
        Assert.Equal(Time(redriven[0]), Time(redriven[1]));
    }

    // The claim's time is not stored, so the lease is held against the time that follows it.
    [Fact]
    public async Task OutboxClaim_Lease_EndsNoLaterThanItsDurationFromNow()
    {
        await using var harness = await HarnessAsync();
        var message = Message();
        await EnqueueCommittedAsync(harness, message);
        var lease = TimeSpan.FromSeconds(30);
        DateTimeOffset until = default;
        DateTimeOffset seenAt = default;
        var publisher = new RecordingPublisher
        {
            OnPublish = async (_, _) =>
            {
                var claimed = await RowAsync(
                    harness,
                    harness.OutboxTable,
                    message.MessageId,
                    "lease_until"
                );
                until = Time(claimed[0]);
                seenAt = await harness.DatabaseNowAsync();
            },
        };
        var dispatcher = harness.Dispatcher(
            publisher,
            options: new() { LeaseDuration = lease, RetryDelay = TimeSpan.Zero }
        );

        Assert.Equal(
            OutboxDispatchResult.Published,
            await dispatcher.DispatchNextAsync(await harness.DispatchConnectionAsync(), Token)
        );

        Assert.True(until <= seenAt + lease, $"{until:O} is more than {lease} after {seenAt:O}.");
    }

    [Fact]
    public async Task InboxRetry_Recorded_IsDueExactlyTheDelayAfterTheFailure()
    {
        await using var harness = await HarnessAsync();
        var message = Incoming();
        await ReceiveCommittedAsync(harness, message);

        Assert.Equal(
            InboxProcessingResult.FailureRecorded,
            await StepAsync(
                harness,
                harness.Processor(retryDelay: Delay),
                new RecordingHandler<TStore> { Failing = true }
            )
        );

        var row = await RowAsync(
            harness,
            harness.InboxTable,
            message.MessageId,
            "last_failed_at, available_at"
        );
        Assert.Equal(Delay, Time(row[1]) - Time(row[0]));
    }

    [Fact]
    public async Task InboxDeadLetterAndRedrive_Recorded_EachStoreOneTime()
    {
        await using var harness = await HarnessAsync();
        var message = Incoming();
        await DeadLetterAsync(harness, "billing.stopped", message);
        var stopped = await RowAsync(
            harness,
            harness.InboxTable,
            message.MessageId,
            "last_failed_at, dead_lettered_at"
        );
        Assert.Equal(Time(stopped[0]), Time(stopped[1]));

        await using (var transaction = await harness.BeginAsync())
        {
            var letter = await harness.InboxDeadLetters.GetAsync(
                transaction.Transaction,
                Subscription,
                Producer,
                message.MessageId,
                Token
            );
            Assert.NotNull(letter);
            Assert.Equal(
                DeadLetterRedriveResult.Redriven,
                await harness.InboxDeadLetters.RedriveAsync(
                    transaction.Transaction,
                    Subscription,
                    Producer,
                    message.MessageId,
                    letter.ReceiptId,
                    letter.Revision,
                    Token
                )
            );
            await transaction.CommitAsync();
        }

        var redriven = await RowAsync(
            harness,
            harness.InboxTable,
            message.MessageId,
            "last_redriven_at, available_at"
        );
        Assert.Equal(Time(redriven[0]), Time(redriven[1]));
    }

    // A failure is recorded after the handler ran, so its time is not from before: not the start
    // of the caller's transaction and not a time read before the handler.
    [Fact]
    public async Task InboxFailure_AfterTheHandlerRan_IsTimedNoEarlierThanTheHandler()
    {
        await using var harness = await HarnessAsync();
        var message = Incoming();
        await ReceiveCommittedAsync(harness, message);
        DateTimeOffset during = default;
        var handler = new InvoiceHandler<TStore>(harness)
        {
            // Returns once the database clock has moved on inside the handler, so a time read
            // before the handler is strictly earlier.
            AfterWrite = async (_, _) => during = await harness.CutoffAfterCompletedWorkAsync(),
            Failing = true,
        };

        Assert.Equal(
            InboxProcessingResult.FailureRecorded,
            await StepAsync(harness, harness.Processor(), handler)
        );

        Assert.NotEqual(default, during);
        var row = await RowAsync(harness, harness.InboxTable, message.MessageId, "last_failed_at");
        Assert.True(Time(row[0]) >= during, $"{Time(row[0]):O} is before {during:O}.");
    }

    // A stored time as the driver reads it: SQLite holds Unix milliseconds.
    private static DateTimeOffset Time(object stored) =>
        stored switch
        {
            DateTimeOffset time => time,
            DateTime time => new DateTimeOffset(time),
            long milliseconds => DateTimeOffset.FromUnixTimeMilliseconds(milliseconds),
            _ => throw new InvalidOperationException($"{stored} is not a stored time."),
        };
}
