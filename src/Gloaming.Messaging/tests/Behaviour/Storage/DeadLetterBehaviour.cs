using System.Text.Json;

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
    public async Task OutboxDeadLetterPageContinuation_FromAnotherTableWithIdenticalRows_IsRejected()
    {
        await using var harness = await HarnessAsync();
        await DeadLetterAsync(harness, "billing.refused", Message(), Message(), Message());
        var copies = await harness.CopyTablesAsync();

        await AssertContinuationBelongsToItsTableAsync(
            harness,
            [harness.OutboxDeadLetters, .. copies.Select(copy => copy.Outbox)],
            (store, transaction, query) => store.ListAsync(transaction, Route, query, Token)
        );
    }

    [Fact]
    public async Task InboxDeadLetterPageContinuation_FromAnotherTableWithIdenticalRows_IsRejected()
    {
        await using var harness = await HarnessAsync();
        await DeadLetterAsync(harness, "billing.refused", Incoming(), Incoming(), Incoming());
        var copies = await harness.CopyTablesAsync();

        await AssertContinuationBelongsToItsTableAsync(
            harness,
            [harness.InboxDeadLetters, .. copies.Select(copy => copy.Inbox)],
            (store, transaction, query) =>
                store.ListAsync(transaction, Subscription, Producer, query, Token)
        );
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

    [Fact]
    public async Task OutboxDeadLetterPages_LettersRedrivenAfterAPageContinuation_LeaveThePages()
    {
        await using var harness = await HarnessAsync();
        await DeadLetterAsync(
            harness,
            "billing.refused",
            Message(),
            Message(),
            Message(),
            Message()
        );
        var store = harness.OutboxDeadLetters;
        var first = await ReadAsync(harness, tx =>
            store.ListAsync(tx, Route, new() { PageSize = 2 }, Token)
        );
        var after = new DeadLetterQuery { After = first.NextCursor };
        var rest = await ReadAsync(harness, tx => store.ListAsync(tx, Route, after, Token));
        Assert.Equal(2, rest.Items.Count);

        foreach (var letter in rest.Items)
            Assert.Equal(
                DeadLetterRedriveResult.Redriven,
                await ReadAsync(harness, tx =>
                    store.RedriveAsync(tx, Route, letter.MessageId, letter.Revision, Token)
                )
            );

        Assert.Empty(
            (await ReadAsync(harness, tx => store.ListAsync(tx, Route, after, Token))).Items
        );
        Assert.Null(
            await ReadAsync(harness, tx =>
                store.GetAsync(tx, Route, rest.Items[0].MessageId, Token)
            )
        );
    }

    [Fact]
    public async Task InboxDeadLetterPageContinuation_AfterItsRowsAreRedriven_ReturnsAnEmptyPageOnAFreshStore()
    {
        await using var harness = await HarnessAsync();
        await DeadLetterAsync(
            harness,
            "billing.refused",
            Incoming(),
            Incoming(),
            Incoming(),
            Incoming()
        );
        var letters = await ListAsync(new() { PageSize = 2 });
        Assert.NotNull(letters.NextCursor);

        foreach (var letter in (await ListAsync(new())).Items)
            Assert.Equal(DeadLetterRedriveResult.Redriven, await RedriveAsync(harness, letter));

        // The harness resolves a new store on each access, so nothing is kept from the first page.
        var continued = await ListAsync(new() { PageSize = 2, After = letters.NextCursor });
        Assert.Empty(continued.Items);
        Assert.Null(continued.NextCursor);
        Assert.Equal(
            InboxProcessingResult.FailureRecorded,
            await StepAsync(
                harness,
                harness.Processor(new InboxPolicy<TStore>("billing.refused")),
                new RecordingHandler<TStore> { Failing = true }
            )
        );
        Assert.Single((await ListAsync(new())).Items);

        Task<DeadLetterPage<InboxDeadLetter>> ListAsync(DeadLetterQuery query) =>
            ReadAsync(harness, tx =>
                harness.InboxDeadLetters.ListAsync(tx, Subscription, Producer, query, Token)
            );
    }

    // A redrive starts the policy's budget again and keeps the envelope, the queue time and the
    // lifetime counts. A revision observed before a later failure stays stale.
    [Fact]
    public async Task OutboxMessage_DeadLetteredByARetryBudgetThenRedriven_KeepsItsEnvelopeAndCounts()
    {
        await using var harness = await HarnessAsync();
        var message = new OutgoingMessage(
            Guid.NewGuid(),
            Route,
            "billing.invoice-issued",
            2,
            Amount(),
            "tenant-alpha",
            "conversation",
            "parent",
            "00-12345678901234567890123456789012-1234567890123456-01",
            "proof=retained"
        );
        await EnqueueCommittedAsync(harness, message);
        object[] retained = await RetainedAsync();
        var publisher = new RecordingPublisher { Failing = true };
        var budget = harness.Dispatcher(
            publisher,
            new OutboxPolicy<TStore>(failure =>
                failure.FailuresSinceRedrive < 2
                    ? new FailureDecision.RetryAfter(TimeSpan.Zero, "transient")
                    : new FailureDecision.DeadLetter("budget")
            )
        );
        var connection = await harness.DispatchConnectionAsync();
        await DispatchAsync(budget, OutboxDispatchResult.FailureRecorded);
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.OutboxTable,
                "attempts = 1 AND revision = 2 AND failure_count = 1 AND failures_since_redrive = 1 AND lease_token IS NULL"
            )
        );
        await DispatchAsync(budget, OutboxDispatchResult.FailureRecorded);
        await DispatchAsync(budget, OutboxDispatchResult.NoWork);
        var stopped = await LetterAsync();
        Assert.Equal(
            (2L, 2L, 2L),
            (stopped.Attempts, stopped.FailureCount, stopped.FailuresSinceRedrive)
        );

        object[] lastFailure = await LastFailureAsync();
        Assert.Equal(DeadLetterRedriveResult.Redriven, await RedriveAsync(stopped.Revision));
        Assert.Equal(DeadLetterRedriveResult.NotApplied, await RedriveAsync(stopped.Revision));
        Assert.Equal(lastFailure, await LastFailureAsync());
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.OutboxTable,
                "dead_lettered_at IS NULL AND failures_since_redrive = 0 AND failure_count = 2 AND redrive_count = 1"
            )
        );
        await DispatchAsync(
            harness.Dispatcher(publisher, new OutboxPolicy<TStore>("review")),
            OutboxDispatchResult.FailureRecorded
        );
        var again = await LetterAsync();
        Assert.Equal(
            (3L, 1L, 1L),
            (again.FailureCount, again.FailuresSinceRedrive, again.RedriveCount)
        );
        Assert.Equal(DeadLetterRedriveResult.NotApplied, await RedriveAsync(stopped.Revision));
        lastFailure = await LastFailureAsync();
        Assert.Equal(DeadLetterRedriveResult.Redriven, await RedriveAsync(again.Revision));
        Assert.Equal(DeadLetterRedriveResult.NotApplied, await RedriveAsync(again.Revision));
        Assert.Equal(lastFailure, await LastFailureAsync());
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.OutboxTable,
                "dead_lettered_at IS NULL AND failures_since_redrive = 0 AND failure_count = 3 AND redrive_count = 2 AND last_failed_at IS NOT NULL"
            )
        );

        publisher.Failing = false;
        await DispatchAsync(harness.Dispatcher(publisher), OutboxDispatchResult.Published);

        // What is published is read back from the row, so it is the envelope as it was enqueued.
        var published = Assert.Single(publisher.Messages);
        Assert.Equal(
            (message.MessageId, message.RouteKey, message.MessageName, message.SchemaVersion),
            (
                published.MessageId,
                published.RouteKey,
                published.MessageName,
                published.SchemaVersion
            )
        );
        Assert.Equal(
            (message.TenantKey, message.CorrelationId, message.CausationId),
            (published.TenantKey, published.CorrelationId, published.CausationId)
        );
        Assert.Equal(
            (message.TraceParent, message.TraceState),
            (published.TraceParent, published.TraceState)
        );
        Assert.True(JsonElement.DeepEquals(message.Payload, published.Payload));
        Assert.Equal(retained, await RetainedAsync());
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.OutboxTable,
                "dispatched_at IS NOT NULL AND attempts = 4 AND failure_count = 3 AND redrive_count = 2"
            )
        );
        long completed = Convert.ToInt64(
            (await RowAsync(harness, harness.OutboxTable, message.MessageId, "revision"))[0],
            System.Globalization.CultureInfo.InvariantCulture
        );
        Assert.Equal(DeadLetterRedriveResult.NotApplied, await RedriveAsync(completed));

        async Task DispatchAsync(
            IOutboxDispatcher<TStore> dispatcher,
            OutboxDispatchResult expected
        ) => Assert.Equal(expected, await dispatcher.DispatchNextAsync(connection, Token));

        Task<object[]> RetainedAsync() =>
            RowAsync(
                harness,
                harness.OutboxTable,
                message.MessageId,
                "route_key, message_name, schema_version, payload, tenant_key, correlation_id, causation_id, trace_parent, trace_state, queued_at"
            );

        Task<object[]> LastFailureAsync() =>
            RowAsync(
                harness,
                harness.OutboxTable,
                message.MessageId,
                "last_failed_at, last_failure_code"
            );

        async Task<OutboxDeadLetter> LetterAsync() =>
            Assert.IsType<OutboxDeadLetter>(
                await ReadAsync(harness, tx =>
                    harness.OutboxDeadLetters.GetAsync(tx, Route, message.MessageId, Token)
                )
            );

        Task<DeadLetterRedriveResult> RedriveAsync(long revision) =>
            ReadAsync(harness, tx =>
                harness.OutboxDeadLetters.RedriveAsync(
                    tx,
                    Route,
                    message.MessageId,
                    revision,
                    Token
                )
            );
    }

    [Fact]
    public async Task Delivery_RedrivenTwiceAcrossFreshProcessors_KeepsItsCountsIdentityAndDeduplication()
    {
        await using var harness = await HarnessAsync();
        var message = new IncomingMessage(
            Guid.NewGuid(),
            Producer,
            "orders.placed",
            2,
            Amount(),
            "tenant-alpha",
            "conversation",
            "parent",
            "00-12345678901234567890123456789012-1234567890123456-01",
            "proof=retained"
        );
        await ReceiveCommittedAsync(harness, message);
        object[] retained = await RetainedAsync();
        var handler = new InvoiceHandler<TStore>(harness) { Failing = true };

        // A failing attempt also enqueues a reply, which goes with its rollback.
        handler.AfterWrite = (delivery, token) =>
            handler.Failing
                ? harness.Outbox.EnqueueAsync(delivery.Transaction, Message(), token)
                : Task.CompletedTask;
        var budget = new InboxPolicy<TStore>(failure =>
            failure.FailuresSinceRedrive < 2
                ? new FailureDecision.RetryAfter(TimeSpan.FromHours(1), "temporary")
                : new FailureDecision.DeadLetter("review")
        );
        await ProcessAsync(budget, InboxProcessingResult.FailureRecorded);
        Assert.Equal(0L, await CountAsync(harness, harness.InvoiceTable));
        Assert.Equal(0L, await CountAsync(harness, harness.OutboxTable));
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.InboxTable,
                "failure_count = 1 AND dead_lettered_at IS NULL"
            )
        );
        await ProcessAsync(budget, InboxProcessingResult.NoWork);
        await harness.SetAsync(
            harness.InboxTable,
            message.MessageId,
            "available_at = @at",
            (await harness.DatabaseNowAsync()).AddSeconds(-1)
        );
        await ProcessAsync(budget, InboxProcessingResult.FailureRecorded);
        await ProcessAsync(budget, InboxProcessingResult.NoWork);
        var stopped = await LetterAsync();
        Assert.Equal((2L, 2L, "review"), Counts(stopped));
        Assert.Equal(
            InboxReceiveResult.AlreadyReceived,
            await ReceiveCommittedAsync(harness, message)
        );
        await Assert.ThrowsAsync<InboxMessageConflictException>(() =>
            ReceiveCommittedAsync(
                harness,
                new(message.MessageId, Producer, "orders.placed", 2, Json("{\"amount\":8}"))
            )
        );
        object[] lastFailure = await LastFailureAsync();
        Assert.Equal(DeadLetterRedriveResult.Redriven, await RedriveAsync(harness, stopped));
        Assert.Equal(DeadLetterRedriveResult.NotApplied, await RedriveAsync(harness, stopped));
        Assert.Equal(lastFailure, await LastFailureAsync());
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.InboxTable,
                "dead_lettered_at IS NULL AND failures_since_redrive = 0 AND failure_count = 2 AND redrive_count = 1 AND last_redriven_at IS NOT NULL"
            )
        );

        // A later decision can stop the delivery at once; the first redrive stays stale.
        await ProcessAsync(
            new InboxPolicy<TStore>("permanent"),
            InboxProcessingResult.FailureRecorded
        );
        var again = await LetterAsync();
        Assert.Equal((3L, 1L, "permanent"), Counts(again));
        Assert.Equal(DeadLetterRedriveResult.NotApplied, await RedriveAsync(harness, stopped));
        lastFailure = await LastFailureAsync();
        Assert.Equal(DeadLetterRedriveResult.Redriven, await RedriveAsync(harness, again));
        Assert.Equal(lastFailure, await LastFailureAsync());
        handler.Failing = false;
        await ProcessAsync(budget, InboxProcessingResult.Processed);

        Assert.Equal(1L, await CountAsync(harness, harness.InvoiceTable));
        Assert.Equal(0L, await CountAsync(harness, harness.OutboxTable));
        var handled = Assert.Single(handler.Handled);
        Assert.Equal(
            (message.MessageId, message.ProducerKey, message.MessageName, message.SchemaVersion),
            (handled.MessageId, handled.ProducerKey, handled.MessageName, handled.SchemaVersion)
        );
        Assert.Equal(
            (message.TenantKey, message.CorrelationId, message.CausationId),
            (handled.TenantKey, handled.CorrelationId, handled.CausationId)
        );
        Assert.Equal(
            (message.TraceParent, message.TraceState),
            (handled.TraceParent, handled.TraceState)
        );
        Assert.True(JsonElement.DeepEquals(message.Payload, handled.Payload));
        Assert.Equal(retained, await RetainedAsync());
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.InboxTable,
                "processed_at IS NOT NULL AND revision = 6 AND failure_count = 3 AND failures_since_redrive = 0 AND redrive_count = 2 AND last_failure_code = 'permanent'"
            )
        );
        Assert.Equal(
            InboxReceiveResult.AlreadyReceived,
            await ReceiveCommittedAsync(harness, message)
        );
        Assert.Equal(
            DeadLetterRedriveResult.NotApplied,
            await ReadAsync(harness, tx =>
                harness.InboxDeadLetters.RedriveAsync(
                    tx,
                    Subscription,
                    Producer,
                    message.MessageId,
                    again.ReceiptId,
                    6,
                    Token
                )
            )
        );

        // Each step resolves a processor of its own.
        async Task ProcessAsync(InboxPolicy<TStore> policy, InboxProcessingResult expected) =>
            Assert.Equal(expected, await StepAsync(harness, harness.Processor(policy), handler));

        Task<object[]> RetainedAsync() =>
            RowAsync(
                harness,
                harness.InboxTable,
                message.MessageId,
                "receipt_id, message_name, schema_version, payload, tenant_key, correlation_id, causation_id, trace_parent, trace_state, received_at"
            );

        Task<object[]> LastFailureAsync() =>
            RowAsync(
                harness,
                harness.InboxTable,
                message.MessageId,
                "last_failed_at, last_failure_code"
            );

        async Task<InboxDeadLetter> LetterAsync() => await GetAsync(harness, message.MessageId);

        static (long, long, string) Counts(InboxDeadLetter letter) =>
            (letter.FailureCount, letter.FailuresSinceRedrive, letter.LastFailureCode);
    }

    // The recreated receipt reaches the same revision, so only its ID tells the two apart.
    [Fact]
    public async Task InboxRedrive_WithTheDeletedReceiptsId_IsNotAppliedToTheRecreatedReceipt()
    {
        await using var harness = await HarnessAsync();
        var message = Incoming();
        await DeadLetterAsync(harness, "billing.refused", message);
        var original = await GetAsync(harness, message.MessageId);
        Assert.Equal(DeadLetterRedriveResult.Redriven, await RedriveAsync(harness, original));
        Assert.Equal(
            InboxProcessingResult.Processed,
            await StepAsync(harness, harness.Processor(), new RecordingHandler<TStore>())
        );
        var cutoff = await harness.CutoffAfterCompletedWorkAsync();
        Assert.Equal(
            1,
            await ReadAsync(harness, tx =>
                harness.DeleteProcessedAsync(tx, Subscription, Producer, cutoff)
            )
        );
        await DeadLetterAsync(harness, "billing.refused", message);

        var recreated = await GetAsync(harness, message.MessageId);
        Assert.Equal(original.Revision, recreated.Revision);
        Assert.NotEqual(original.ReceiptId, recreated.ReceiptId);
        Assert.NotEqual(Guid.Empty, recreated.ReceiptId);
        Assert.Equal(DeadLetterRedriveResult.NotApplied, await RedriveAsync(harness, original));
        object[] receipt = await ReceiptAsync();
        Assert.Equal(DeadLetterRedriveResult.Redriven, await RedriveAsync(harness, recreated));
        Assert.Equal(DeadLetterRedriveResult.NotApplied, await RedriveAsync(harness, recreated));
        Assert.Equal(receipt, await ReceiptAsync());
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.InboxTable,
                "failure_count = 1 AND redrive_count = 1 AND failures_since_redrive = 0"
            )
        );

        Task<object[]> ReceiptAsync() =>
            RowAsync(harness, harness.InboxTable, message.MessageId, "receipt_id");
    }

    private static async Task<InboxDeadLetter> GetAsync(
        StorageHarness<TStore> harness,
        Guid messageId
    ) =>
        Assert.IsType<InboxDeadLetter>(
            await ReadAsync(harness, tx =>
                harness.InboxDeadLetters.GetAsync(tx, Subscription, Producer, messageId, Token)
            )
        );

    private static Task<DeadLetterRedriveResult> RedriveAsync(
        StorageHarness<TStore> harness,
        InboxDeadLetter letter
    ) =>
        ReadAsync(harness, tx =>
            harness.InboxDeadLetters.RedriveAsync(
                tx,
                Subscription,
                Producer,
                letter.MessageId,
                letter.ReceiptId,
                letter.Revision,
                Token
            )
        );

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

    // Each table pages its three letters. The tables hold the same rows, so only the table that a
    // continuation was issued for can make another table refuse it.
    private static async Task AssertContinuationBelongsToItsTableAsync<TReader, TLetter>(
        StorageHarness<TStore> harness,
        TReader[] tables,
        Func<
            TReader,
            System.Data.Common.DbTransaction,
            DeadLetterQuery,
            Task<DeadLetterPage<TLetter>>
        > list
    )
        where TLetter : IDeadLetter
    {
        Assert.Equal(3, tables.Length);
        var query = new DeadLetterQuery { PageSize = 2, FailureCode = "billing.refused" };
        var firsts = new List<DeadLetterPage<TLetter>>();
        foreach (var table in tables)
        {
            var first = await ListAsync(table, query);
            var rest = await ListAsync(table, query with { After = first.NextCursor });
            var all = await ListAsync(table, query with { PageSize = 3 });
            Assert.Equal(all.Items, first.Items.Concat(rest.Items));
            Assert.Null(rest.NextCursor);
            Assert.Null(all.NextCursor);
            firsts.Add(first);
        }

        Assert.All(firsts, page => Assert.Equal(firsts[0].Items, page.Items));
        for (int issued = 0; issued < tables.Length; issued++)
        for (int presented = 0; presented < tables.Length; presented++)
            if (issued != presented)
                await Assert.ThrowsAsync<ArgumentException>("after", () =>
                    ListAsync(tables[presented], query with { After = firsts[issued].NextCursor })
                );

        Task<DeadLetterPage<TLetter>> ListAsync(TReader table, DeadLetterQuery request) =>
            ReadAsync(harness, transaction => list(table, transaction, request));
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
