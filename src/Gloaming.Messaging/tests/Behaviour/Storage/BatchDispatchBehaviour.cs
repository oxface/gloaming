using System.Collections.Concurrent;
using System.Diagnostics;

namespace Gloaming.Messaging.StorageBehaviour;

// What a batch writes: which rows one claim takes, the row each outcome leaves, and what the two
// transactions keep when the database refuses one of them. The sequence of a batch, with its deadline
// and cancellation, needs no database: OutboxBatchTests proves it. Batches that compete are in
// ConcurrentBatchBehaviour.
public abstract class BatchDispatchBehaviour<TStore> : StorageSuite<TStore>
{
    private static readonly string[] Outcomes =
    [
        "accepted",
        "retried",
        "stopped",
        "unreadable",
        "taken",
    ];

    // A fresh database with the outbox, inbox and invoices tables.
    protected abstract Task<StorageHarness<TStore>> HarnessAsync();

    // The same five messages, dispatched one by one, in batches of one and in one batch.
    [Fact]
    public async Task Batch_WithEveryOutcome_LeavesTheRowsThatSingleDispatchesLeave()
    {
        await using var harness = await HarnessAsync();
        var connection = await harness.DispatchConnectionAsync();

        var single = await RowsAfterAsync("single", async dispatcher =>
        {
            List<OutboxDispatchResult> results = [];
            for (int message = 0; message < Outcomes.Length; message++)
                results.Add(await dispatcher.DispatchNextAsync(connection, Token));

            Assert.Equal(
                [
                    OutboxDispatchResult.Published,
                    OutboxDispatchResult.ClaimLost,
                    OutboxDispatchResult.FailureRecorded,
                    OutboxDispatchResult.FailureRecorded,
                    OutboxDispatchResult.FailureRecorded,
                ],
                results.Order()
            );
        });
        var ofOne = await RowsAfterAsync("of-one", async dispatcher =>
        {
            List<OutboxBatchResult> results = [];
            for (int message = 0; message < Outcomes.Length; message++)
                results.Add(await dispatcher.DispatchBatchAsync(connection, 1, Token));

            Assert.Equal(1, results.Count(result => result == new OutboxBatchResult(1, 0, 0)));
            Assert.Equal(3, results.Count(result => result == new OutboxBatchResult(0, 1, 0)));
            Assert.Equal(1, results.Count(result => result == new OutboxBatchResult(0, 0, 1)));
        });
        var batch = await RowsAfterAsync("batch", async dispatcher =>
        {
            Assert.Equal(
                new OutboxBatchResult(1, 3, 1),
                await dispatcher.DispatchBatchAsync(connection, 10, Token)
            );
            Assert.Equal(0, (await dispatcher.DispatchBatchAsync(connection, 10, Token)).Claimed);
        });

        Assert.Equal(single, ofOne);
        Assert.Equal(single, batch);

        async Task<IReadOnlyDictionary<string, string>> RowsAfterAsync(
            string route,
            Func<IOutboxDispatcher<TStore>, Task> dispatch
        )
        {
            var messages = Outcomes.ToDictionary(outcome => outcome, _ => Message(route));
            await EnqueueCommittedAsync(harness, [.. messages.Values]);
            await harness.SetAsync(
                harness.OutboxTable,
                messages["unreadable"].MessageId,
                "message_name = ''"
            );
            var publisher = new RecordingPublisher
            {
                OnPublish = async (message, _) =>
                {
                    string outcome = Outcome(message);
                    if (outcome is "retried" or "stopped")
                        throw new IOException(outcome);

                    // As a successor's claim does after the lease has expired.
                    if (outcome == "taken")
                        await harness.SetAsync(
                            harness.OutboxTable,
                            message.MessageId,
                            $"lease_token = '{Guid.NewGuid():D}'"
                        );
                },
            };
            var policy = new OutboxPolicy<TStore>(failure =>
                Outcome(failure.Message) == "retried"
                    ? new FailureDecision.RetryAfter(TimeSpan.FromHours(1), "later")
                    : new FailureDecision.DeadLetter("never")
            );

            var before = await harness.DatabaseNowAsync();
            await dispatch(
                harness.Dispatcher(
                    publisher,
                    policy,
                    new()
                    {
                        LeaseDuration = TimeSpan.FromMinutes(1),
                        RetryDelay = TimeSpan.Zero,
                        Routes = new OutboxRoutes.Only([route]),
                    }
                )
            );

            var after = await harness.DatabaseNowAsync();
            var rows = new Dictionary<string, string>();
            foreach (var (outcome, message) in messages)
            {
                var times = await RowAsync(
                    harness,
                    harness.OutboxTable,
                    message.MessageId,
                    "dispatched_at, last_failed_at, dead_lettered_at, available_at, lease_until"
                );
                if (outcome == "accepted")
                    Assert.InRange(Time(times[0]), before, after);
                if (outcome is "retried" or "stopped" or "unreadable")
                    Assert.InRange(Time(times[1]), before, after);
                if (outcome is "stopped" or "unreadable")
                    Assert.Equal(Time(times[1]), Time(times[2]));
                if (outcome == "retried")
                    Assert.Equal(TimeSpan.FromHours(1), Time(times[3]) - Time(times[1]));
                if (outcome == "taken")
                    Assert.InRange(Time(times[4]), before.AddMinutes(1), after.AddMinutes(1));

                rows[outcome] = string.Join(
                    ", ",
                    await RowAsync(
                        harness,
                        harness.OutboxTable,
                        message.MessageId,
                        """
                        attempts, revision, failure_count, failures_since_redrive, last_failure_code,
                        CASE WHEN dispatched_at IS NULL THEN 'pending' ELSE 'dispatched' END,
                        CASE WHEN dead_lettered_at IS NULL THEN 'alive' ELSE 'dead' END,
                        CASE WHEN lease_token IS NULL AND lease_until IS NULL THEN 'free' ELSE 'leased' END,
                        CASE WHEN available_at > last_failed_at THEN 'delayed' ELSE 'due' END
                        """
                    )
                );
            }

            return rows;

            string Outcome(OutgoingMessage message) =>
                messages.Single(pair => pair.Value.MessageId == message.MessageId).Key;
        }
    }

    // The size bounds the claim, which takes the oldest messages, and the publisher gets them oldest
    // first. One lease token holds them all.
    [Fact]
    public async Task Batch_SmallerThanTheBacklog_ClaimsTheOldestAndStartsThemInOrder()
    {
        await using var harness = await HarnessAsync();
        var messages = Enumerable.Range(0, 5).Select(_ => Message()).ToArray();
        await EnqueueCommittedAsync(harness, messages);
        var now = await harness.DatabaseNowAsync();
        for (int index = 0; index < messages.Length; index++)
            await harness.SetAsync(
                harness.OutboxTable,
                messages[index].MessageId,
                "available_at = @at",
                now.AddMinutes(-1 - index)
            );

        var started = new ConcurrentQueue<Guid>();
        long tokens = 0;
        var publisher = new RecordingPublisher
        {
            OnPublish = async (message, _) =>
            {
                started.Enqueue(message.MessageId);
                if (message.MessageId == messages[4].MessageId)
                    tokens = await CountAsync(
                        harness,
                        $"(SELECT DISTINCT lease_token FROM {harness.OutboxTable} WHERE lease_token IS NOT NULL) AS tokens"
                    );
            },
        };

        Assert.Equal(
            new OutboxBatchResult(3, 0, 0),
            await harness
                .Dispatcher(publisher)
                .DispatchBatchAsync(await harness.DispatchConnectionAsync(), 3, Token)
        );

        Assert.Equal(
            [messages[4].MessageId, messages[3].MessageId, messages[2].MessageId],
            started
        );
        Assert.Equal(1L, tokens);
        Assert.Equal(
            2L,
            await CountAsync(
                harness,
                harness.OutboxTable,
                "attempts = 0 AND revision = 0 AND dispatched_at IS NULL AND lease_token IS NULL"
            )
        );
    }

    // The leases have ended before the claim commits, and where a claim repeats a statement for
    // each message, before its last statement runs. A claim takes no message that it already holds.
    [Fact]
    public async Task Batch_WhoseLeasesEndDuringItsClaim_TakesEachMessageOnce()
    {
        await using var harness = await HarnessAsync();
        const int messages = 50;
        await EnqueueCommittedAsync(
            harness,
            [.. Enumerable.Range(0, messages).Select(_ => Message())]
        );
        var publisher = new RecordingPublisher();
        var dispatcher = harness.Dispatcher(
            publisher,
            options: new()
            {
                LeaseDuration = TimeSpan.FromMicroseconds(1),
                RetryDelay = TimeSpan.Zero,
            }
        );

        Assert.Equal(
            new OutboxBatchResult(messages, 0, 0),
            await dispatcher.DispatchBatchAsync(
                await harness.DispatchConnectionAsync(),
                2 * messages,
                Token
            )
        );

        Assert.Equal(messages, publisher.Messages.Count);
        Assert.Equal(
            (long)messages,
            await CountAsync(
                harness,
                harness.OutboxTable,
                "dispatched_at IS NOT NULL AND attempts = 1"
            )
        );
    }

    // The completion is one statement for all, and the token decides for each row: the outcome of
    // the one message whose token a successor replaced is a lost claim, and the others complete.
    [Fact]
    public async Task Batch_WithOneTokenReplaced_LosesExactlyThatClaim()
    {
        await using var harness = await HarnessAsync();
        var messages = Enumerable.Range(0, 10).Select(_ => Message()).ToArray();
        var taken = messages[4];
        await EnqueueCommittedAsync(harness, messages);
        var results = new ConcurrentDictionary<string, string?>();
        using var spans = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Gloaming.Messaging",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllData,
            ActivityStopped = span =>
            {
                if (span.GetTagItem("messaging.message.id") is string id)
                    results[id] = span.GetTagItem("gloaming.messaging.result") as string;
            },
        };
        ActivitySource.AddActivityListener(spans);
        var publisher = new RecordingPublisher
        {
            OnPublish = (message, _) =>
                message.MessageId == taken.MessageId
                    ? harness.SetAsync(
                        harness.OutboxTable,
                        taken.MessageId,
                        $"lease_token = '{Guid.NewGuid():D}'"
                    )
                    : Task.CompletedTask,
        };

        Assert.Equal(
            new OutboxBatchResult(9, 0, 1),
            await harness
                .Dispatcher(publisher)
                .DispatchBatchAsync(await harness.DispatchConnectionAsync(), 10, Token)
        );

        foreach (var message in messages)
        {
            var row = await RowAsync(
                harness,
                harness.OutboxTable,
                message.MessageId,
                "CASE WHEN dispatched_at IS NULL THEN 'pending' ELSE 'dispatched' END, revision"
            );
            bool lost = message == taken;
            Assert.Equal([lost ? "pending" : "dispatched", lost ? 1L : 2L], row);
            Assert.Equal(lost ? "claim_lost" : "published", results[message.MessageId.ToString()]);
        }
    }

    // The database refuses the completion of one accepted message. No completion of the batch is
    // kept, the failure is recorded all the same, and the accepted messages are published again.
    [Fact]
    public async Task Batch_WhoseCompletionTheDatabaseRefuses_KeepsNoneAndPublishesTheMessagesAgain()
    {
        await using var harness = await HarnessAsync();
        var accepted = Message();
        var refused = Second();
        var failing = Message();
        await EnqueueCommittedAsync(harness, accepted, refused, failing);
        await harness.RefuseWritesUnlessAsync(
            harness.OutboxTable,
            "dispatched_at IS NULL OR schema_version = 1"
        );
        var publisher = new RecordingPublisher
        {
            OnPublish = (message, _) =>
                message.MessageId == failing.MessageId
                    ? Task.FromException(new IOException("network failed"))
                    : Task.CompletedTask,
        };
        var dispatcher = harness.Dispatcher(publisher, new OutboxPolicy<TStore>("stopped"));
        var connection = await harness.DispatchConnectionAsync();

        var failure = await Assert.ThrowsAsync<OutboxBatchNotConfirmedException>(() =>
            dispatcher.DispatchBatchAsync(connection, 10, Token)
        );

        Assert.Equal(new OutboxBatchResult(0, 1, 0), failure.Confirmed);
        Assert.Equal(
            Ids(accepted, refused),
            failure.CompletionFailures.Select(message => message.MessageId).Order()
        );
        AssertRefusedWrite(harness, failure.InnerException);
        Assert.Equal(
            2L,
            await CountAsync(
                harness,
                harness.OutboxTable,
                "lease_token IS NOT NULL AND dispatched_at IS NULL AND attempts = 1 AND failure_count = 0"
            )
        );
        Assert.Equal(
            1L,
            await CountAsync(harness, harness.OutboxTable, "dead_lettered_at IS NOT NULL")
        );
        await harness.AllowWritesAsync(harness.OutboxTable);
        await harness.ExpireOutboxLeaseAsync(accepted.MessageId);
        await harness.ExpireOutboxLeaseAsync(refused.MessageId);
        Assert.Equal(
            new OutboxBatchResult(2, 0, 0),
            await dispatcher.DispatchBatchAsync(connection, 10, Token)
        );
        Assert.Equal(
            Ids(accepted, accepted, refused, refused),
            publisher.Messages.Select(message => message.MessageId).Order()
        );
    }

    // The database refuses one failure record. No failure of the batch is kept, and the completion
    // that committed before stays.
    [Fact]
    public async Task Batch_WhoseFailureRecordTheDatabaseRefuses_KeepsTheCompletionAndTheClaims()
    {
        await using var harness = await HarnessAsync();
        var accepted = Message();
        // Records are written in the order of the IDs, so the database takes one before it refuses
        // the other.
        Guid[] ids = [.. new[] { Guid.NewGuid(), Guid.NewGuid() }.Order()];
        var failing = new OutgoingMessage(ids[0], Route, Route, 1, Amount(), "tenant-alpha");
        var refused = Second(ids[1]);
        await EnqueueCommittedAsync(harness, accepted, failing, refused);
        await harness.RefuseWritesUnlessAsync(
            harness.OutboxTable,
            "failure_count = 0 OR schema_version = 1"
        );
        var publisher = new RecordingPublisher
        {
            OnPublish = (message, _) =>
                message.MessageId == accepted.MessageId
                    ? Task.CompletedTask
                    : Task.FromException(new IOException("network failed")),
        };

        var failure = await Assert.ThrowsAsync<OutboxBatchNotConfirmedException>(async () =>
            await harness
                .Dispatcher(publisher)
                .DispatchBatchAsync(await harness.DispatchConnectionAsync(), 10, Token)
        );

        Assert.Equal(new OutboxBatchResult(1, 0, 0), failure.Confirmed);
        Assert.Equal(
            Ids(failing, refused),
            failure.AccountingFailures.Select(message => message.MessageId).Order()
        );
        AssertRefusedWrite(harness, failure.InnerException);
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.OutboxTable,
                "dispatched_at IS NOT NULL AND lease_token IS NULL"
            )
        );
        Assert.Equal(
            2L,
            await CountAsync(
                harness,
                harness.OutboxTable,
                "lease_token IS NOT NULL AND attempts = 1 AND revision = 1 AND failure_count = 0 AND last_failure_code IS NULL"
            )
        );
    }

    private static IEnumerable<Guid> Ids(params OutgoingMessage[] messages) =>
        messages.Select(message => message.MessageId).Order();

    // A message of the second schema version, which a condition can tell from the others.
    private static OutgoingMessage Second(Guid? messageId = null) =>
        new(messageId ?? Guid.NewGuid(), Route, Route, 2, Amount(), "tenant-alpha");
}
