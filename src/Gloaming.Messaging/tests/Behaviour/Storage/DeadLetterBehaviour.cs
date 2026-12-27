namespace Gloaming.Messaging.StorageBehaviour;

// Dead letters: pages follow the time each was dead-lettered, and an operator's redrive applies
// only to what the operator observed.
public abstract class DeadLetterBehaviour<TStore> : StorageSuite<TStore>
{
    // A fresh database with the outbox, inbox and invoices tables.
    protected abstract Task<StorageHarness<TStore>> HarnessAsync();

    [Fact]
    public async Task OutboxDeadLetterPages_DistinctAndTiedTimes_ListEachLetterOnceInTimeOrder()
    {
        await using var harness = await HarnessAsync();
        var letters = Enumerable.Range(0, 3).Select(_ => Message()).ToArray();
        await DeadLetterAsync(harness, "billing.refused", letters);
        var otherCode = Message();
        await DeadLetterAsync(harness, "billing.other", otherCode);
        var otherRoute = Message("billing.cancelled");
        await DeadLetterAsync(harness, "billing.refused", otherRoute);
        var store = harness.OutboxDeadLetters;

        await AssertPagesFollowTimeAsync(
            harness,
            harness.OutboxTable,
            [.. letters.Select(letter => letter.MessageId)],
            async (transaction, size, after) =>
            {
                var page = await store.ListAsync(
                    transaction,
                    Route,
                    new()
                    {
                        PageSize = size,
                        FailureCode = "billing.refused",
                        After = after,
                    },
                    Token
                );
                return ([.. page.Items.Select(item => item.MessageId)], page.NextCursor);
            }
        );

        await using var reading = await harness.BeginAsync();
        var coded = await store.ListAsync(
            reading.Transaction,
            Route,
            new() { FailureCode = "billing.other" },
            Token
        );
        Assert.Equal(otherCode.MessageId, Assert.Single(coded.Items).MessageId);
        Assert.Empty(
            (
                await store.ListAsync(
                    reading.Transaction,
                    Route,
                    new() { FailureCode = "Billing.Refused" },
                    Token
                )
            ).Items
        );
        Assert.Equal(
            4,
            (await store.ListAsync(reading.Transaction, Route, new(), Token)).Items.Count
        );

        // A continuation belongs to the route it was issued for.
        var page = await store.ListAsync(reading.Transaction, Route, new() { PageSize = 1 }, Token);
        await Assert.ThrowsAsync<ArgumentException>("after", () =>
            store.ListAsync(
                reading.Transaction,
                "billing.cancelled",
                new() { PageSize = 1, After = page.NextCursor },
                Token
            )
        );
        Assert.Equal(
            letters[0].MessageId,
            (
                await store.GetAsync(reading.Transaction, Route, letters[0].MessageId, Token)
            )?.MessageId
        );
        Assert.Null(await store.GetAsync(reading.Transaction, Route, otherRoute.MessageId, Token));
        await reading.CommitAsync();
    }

    [Fact]
    public async Task InboxDeadLetterPages_DistinctAndTiedTimes_ListEachLetterOnceInTimeOrder()
    {
        await using var harness = await HarnessAsync();
        var letters = Enumerable.Range(0, 3).Select(_ => Incoming()).ToArray();
        await DeadLetterAsync(harness, "billing.refused", letters);
        var otherCode = Incoming();
        await DeadLetterAsync(harness, "billing.other", otherCode);
        var otherProducer = Incoming("returns");
        await DeadLetterAsync(harness, "billing.refused", otherProducer);
        var store = harness.InboxDeadLetters;

        await AssertPagesFollowTimeAsync(
            harness,
            harness.InboxTable,
            [.. letters.Select(letter => letter.MessageId)],
            async (transaction, size, after) =>
            {
                var page = await store.ListAsync(
                    transaction,
                    Subscription,
                    Producer,
                    new()
                    {
                        PageSize = size,
                        FailureCode = "billing.refused",
                        After = after,
                    },
                    Token
                );
                return ([.. page.Items.Select(item => item.MessageId)], page.NextCursor);
            }
        );

        await using var reading = await harness.BeginAsync();
        var coded = await store.ListAsync(
            reading.Transaction,
            Subscription,
            Producer,
            new() { FailureCode = "billing.other" },
            Token
        );
        Assert.Equal(otherCode.MessageId, Assert.Single(coded.Items).MessageId);
        Assert.Equal(
            4,
            (await store.ListAsync(reading.Transaction, Subscription, Producer, new(), Token))
                .Items
                .Count
        );
        Assert.Empty(
            (
                await store.ListAsync(
                    reading.Transaction,
                    Subscription,
                    Producer,
                    new() { FailureCode = "Billing.Refused" },
                    Token
                )
            ).Items
        );

        // A continuation belongs to the lane it was issued for.
        var page = await store.ListAsync(
            reading.Transaction,
            Subscription,
            Producer,
            new() { PageSize = 1 },
            Token
        );
        foreach (
            var (subscription, producer) in new[]
            {
                (Subscription, "returns"),
                ("billing.audit", Producer),
            }
        )
            await Assert.ThrowsAsync<ArgumentException>("after", () =>
                store.ListAsync(
                    reading.Transaction,
                    subscription,
                    producer,
                    new() { PageSize = 1, After = page.NextCursor },
                    Token
                )
            );
        Assert.Empty(
            (
                await store.ListAsync(reading.Transaction, "billing.audit", Producer, new(), Token)
            ).Items
        );
        Assert.Equal(
            letters[0].MessageId,
            (
                await store.GetAsync(
                    reading.Transaction,
                    Subscription,
                    Producer,
                    letters[0].MessageId,
                    Token
                )
            )?.MessageId
        );
        Assert.Null(
            await store.GetAsync(
                reading.Transaction,
                Subscription,
                Producer,
                otherProducer.MessageId,
                Token
            )
        );
        await reading.CommitAsync();
    }

    [Fact]
    public async Task OutboxRedrive_OtherRevisionOrRoute_IsNotApplied()
    {
        await using var harness = await HarnessAsync();
        var message = Message();
        await DeadLetterAsync(harness, "billing.refused", message);
        var store = harness.OutboxDeadLetters;

        await using (var transaction = await harness.BeginAsync())
        {
            var letter = await store.GetAsync(
                transaction.Transaction,
                Route,
                message.MessageId,
                Token
            );
            Assert.NotNull(letter);
            Assert.Equal(
                DeadLetterRedriveResult.NotApplied,
                await RedriveAsync(Route, letter.Revision + 1)
            );
            Assert.Equal(
                DeadLetterRedriveResult.NotApplied,
                await RedriveAsync("billing.other", letter.Revision)
            );
            Assert.Equal(
                DeadLetterRedriveResult.Redriven,
                await RedriveAsync(Route, letter.Revision)
            );
            Assert.Equal(
                DeadLetterRedriveResult.NotApplied,
                await RedriveAsync(Route, letter.Revision)
            );
            await transaction.CommitAsync();

            Task<DeadLetterRedriveResult> RedriveAsync(string route, long revision) =>
                store.RedriveAsync(
                    transaction.Transaction,
                    route,
                    message.MessageId,
                    revision,
                    Token
                );
        }

        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.OutboxTable,
                "dead_lettered_at IS NULL AND redrive_count = 1 AND failures_since_redrive = 0 AND failure_count = 1"
            )
        );
    }

    [Fact]
    public async Task InboxRedrive_OtherReceiptRevisionOrLane_IsNotApplied()
    {
        await using var harness = await HarnessAsync();
        var message = Incoming();
        await DeadLetterAsync(harness, "billing.refused", message);
        var store = harness.InboxDeadLetters;

        await using (var transaction = await harness.BeginAsync())
        {
            var letter = await store.GetAsync(
                transaction.Transaction,
                Subscription,
                Producer,
                message.MessageId,
                Token
            );
            Assert.NotNull(letter);
            foreach (
                var (subscription, producer, receipt, revision) in new[]
                {
                    (Subscription, Producer, Guid.NewGuid(), letter.Revision),
                    (Subscription, Producer, letter.ReceiptId, letter.Revision + 1),
                    (Subscription, "returns", letter.ReceiptId, letter.Revision),
                    ("billing.audit", Producer, letter.ReceiptId, letter.Revision),
                }
            )
                Assert.Equal(
                    DeadLetterRedriveResult.NotApplied,
                    await RedriveAsync(subscription, producer, receipt, revision)
                );
            Assert.Equal(
                DeadLetterRedriveResult.Redriven,
                await RedriveAsync(Subscription, Producer, letter.ReceiptId, letter.Revision)
            );
            Assert.Equal(
                DeadLetterRedriveResult.NotApplied,
                await RedriveAsync(Subscription, Producer, letter.ReceiptId, letter.Revision)
            );
            await transaction.CommitAsync();

            Task<DeadLetterRedriveResult> RedriveAsync(
                string subscription,
                string producer,
                Guid receipt,
                long revision
            ) =>
                store.RedriveAsync(
                    transaction.Transaction,
                    subscription,
                    producer,
                    message.MessageId,
                    receipt,
                    revision,
                    Token
                );
        }

        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.InboxTable,
                "dead_lettered_at IS NULL AND redrive_count = 1 AND failures_since_redrive = 0 AND failure_count = 1"
            )
        );
    }

    private static async Task DeadLetterAsync(
        StorageHarness<TStore> harness,
        string code,
        params OutgoingMessage[] messages
    )
    {
        await EnqueueCommittedAsync(harness, messages);
        var dispatcher = harness.Dispatcher(
            new RecordingPublisher { Failing = true },
            new OutboxPolicy<TStore>(code)
        );
        var connection = await harness.DispatchConnectionAsync();
        foreach (var _ in messages)
            Assert.Equal(
                OutboxDispatchResult.FailureRecorded,
                await dispatcher.DispatchNextAsync(connection, Token)
            );
    }

    // Walks the pages one letter at a time. The letters get distinct times in one order and then in
    // the opposite one, so an order by id alone fails one of the walks; then all of them share one
    // time, where the pages follow the order the database itself gives the ids.
    private static async Task AssertPagesFollowTimeAsync(
        StorageHarness<TStore> harness,
        string table,
        Guid[] letters,
        Func<System.Data.Common.DbTransaction, int, string?, Task<(Guid[] Ids, string? Next)>> list
    )
    {
        var first = (await harness.DatabaseNowAsync()).AddMinutes(-10);
        foreach (var expected in new[] { letters, [.. letters.Reverse()] })
        {
            for (int index = 0; index < expected.Length; index++)
                await harness.SetAsync(
                    table,
                    expected[index],
                    "dead_lettered_at = @at",
                    first.AddMinutes(index)
                );
            Assert.Equal(expected, await WalkAsync());

            // A page that holds every letter has no continuation.
            var (all, next) = await ReadAsync(harness, tx => list(tx, expected.Length, null));
            Assert.Equal(expected, all);
            Assert.Null(next);
        }

        foreach (var letter in letters)
            await harness.SetAsync(table, letter, "dead_lettered_at = @at", first);
        Assert.Equal(
            (await harness.MessageIdsInOrderAsync(table)).Where(letters.Contains),
            await WalkAsync()
        );

        Task<List<Guid>> WalkAsync() => ReadAsync(harness, async transaction =>
            {
                var walked = new List<Guid>();
                string? cursor = null;
                do
                {
                    var (ids, next) = await list(transaction, 1, cursor);
                    walked.AddRange(ids);
                    cursor = next;
                } while (cursor is not null && walked.Count <= letters.Length);
                return walked;
            });
    }
}
