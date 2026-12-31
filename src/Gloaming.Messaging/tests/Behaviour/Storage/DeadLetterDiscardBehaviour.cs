namespace Gloaming.Messaging.StorageBehaviour;

// An operator's discard deletes a dead letter that is still the one the operator observed, and no
// other row.
public abstract class DeadLetterDiscardBehaviour<TStore> : StorageSuite<TStore>
{
    // A fresh database with the outbox, inbox and invoices tables.
    protected abstract Task<StorageHarness<TStore>> HarnessAsync();

    [Fact]
    public async Task OutboxDiscard_OfTheObservedDeadLetter_DeletesItOnceAndNoOther()
    {
        await using var harness = await HarnessAsync();
        var message = Message();
        var other = Message();
        await DeadLetterAsync(harness, "billing.refused", message, other);
        var letter = await OutboxLetterAsync(harness, message.MessageId);

        foreach (
            var (route, revision) in new[]
            {
                (Route, letter.Revision + 1),
                ("billing.other", letter.Revision),
            }
        )
            Assert.Equal(
                DeadLetterDiscardResult.NotApplied,
                await DiscardAsync(harness, message.MessageId, revision, route)
            );
        Assert.Equal(2L, await CountAsync(harness, harness.OutboxTable));

        Assert.Equal(
            DeadLetterDiscardResult.Discarded,
            await DiscardAsync(harness, message.MessageId, letter.Revision)
        );
        Assert.Equal(
            DeadLetterDiscardResult.NotApplied,
            await DiscardAsync(harness, message.MessageId, letter.Revision)
        );

        Assert.Equal(1L, await CountAsync(harness, harness.OutboxTable));
        await OutboxLetterAsync(harness, other.MessageId);
    }

    [Fact]
    public async Task InboxDiscard_OfTheObservedDeadLetter_DeletesItOnceAndNoOther()
    {
        await using var harness = await HarnessAsync();
        var message = Incoming();
        var other = Incoming();
        await DeadLetterAsync(harness, "billing.refused", message, other);
        var letter = await InboxLetterAsync(harness, message.MessageId);

        foreach (
            var (subscription, producer, id, receipt, revision) in new[]
            {
                (Subscription, Producer, other.MessageId, letter.ReceiptId, letter.Revision),
                (Subscription, Producer, message.MessageId, Guid.NewGuid(), letter.Revision),
                (Subscription, Producer, message.MessageId, letter.ReceiptId, letter.Revision + 1),
                (Subscription, "returns", message.MessageId, letter.ReceiptId, letter.Revision),
                ("billing.audit", Producer, message.MessageId, letter.ReceiptId, letter.Revision),
            }
        )
            Assert.Equal(
                DeadLetterDiscardResult.NotApplied,
                await ReadAsync(harness, transaction =>
                    harness.InboxDeadLetters.DiscardAsync(
                        transaction,
                        subscription,
                        producer,
                        id,
                        receipt,
                        revision,
                        Token
                    )
                )
            );
        Assert.Equal(2L, await CountAsync(harness, harness.InboxTable));

        Assert.Equal(DeadLetterDiscardResult.Discarded, await DiscardAsync(harness, letter));
        Assert.Equal(DeadLetterDiscardResult.NotApplied, await DiscardAsync(harness, letter));

        Assert.Equal(1L, await CountAsync(harness, harness.InboxTable));
        await InboxLetterAsync(harness, other.MessageId);
    }

    // The message changes twice after the operator read it: it is redriven, and then it fails again.
    [Fact]
    public async Task OutboxDiscard_OfALetterRedrivenSinceItWasRead_IsNotApplied()
    {
        await using var harness = await HarnessAsync();
        var message = Message();
        await DeadLetterAsync(harness, "billing.refused", message);
        var observed = await OutboxLetterAsync(harness, message.MessageId);
        Assert.Equal(
            DeadLetterRedriveResult.Redriven,
            await ReadAsync(harness, transaction =>
                harness.OutboxDeadLetters.RedriveAsync(
                    transaction,
                    Route,
                    message.MessageId,
                    observed.Revision,
                    Token
                )
            )
        );

        // The redriven message waits, so neither the old revision nor its current one applies.
        foreach (long revision in new[] { observed.Revision, observed.Revision + 1 })
            Assert.Equal(
                DeadLetterDiscardResult.NotApplied,
                await DiscardAsync(harness, message.MessageId, revision)
            );

        Assert.Equal(
            new OutboxDispatchResult(0, 1, 0),
            await harness
                .Dispatcher(
                    new RecordingPublisher { Failing = true },
                    new OutboxPolicy<TStore>("billing.refused")
                )
                .DispatchAsync(await harness.DispatchConnectionAsync(), 1, Token)
        );
        Assert.Equal(
            DeadLetterDiscardResult.NotApplied,
            await DiscardAsync(harness, message.MessageId, observed.Revision)
        );
        await OutboxLetterAsync(harness, message.MessageId);
    }

    [Fact]
    public async Task InboxDiscard_OfALetterRedrivenSinceItWasRead_IsNotApplied()
    {
        await using var harness = await HarnessAsync();
        var message = Incoming();
        await DeadLetterAsync(harness, "billing.refused", message);
        var observed = await InboxLetterAsync(harness, message.MessageId);
        Assert.Equal(
            DeadLetterRedriveResult.Redriven,
            await ReadAsync(harness, transaction =>
                harness.InboxDeadLetters.RedriveAsync(
                    transaction,
                    Subscription,
                    Producer,
                    message.MessageId,
                    observed.ReceiptId,
                    observed.Revision,
                    Token
                )
            )
        );

        // The redriven delivery waits, so neither the old revision nor its current one applies.
        foreach (long revision in new[] { observed.Revision, observed.Revision + 1 })
            Assert.Equal(
                DeadLetterDiscardResult.NotApplied,
                await DiscardAsync(harness, observed with { Revision = revision })
            );

        Assert.Equal(
            new InboxProcessingResult(0, 1),
            await StepAsync(
                harness,
                harness.Processor(new InboxPolicy<TStore>("billing.refused")),
                new RecordingHandler<TStore> { Failing = true }
            )
        );
        Assert.Equal(DeadLetterDiscardResult.NotApplied, await DiscardAsync(harness, observed));
        await InboxLetterAsync(harness, message.MessageId);
    }

    // Each call names the row's current revision, so only the row's state can refuse the discard.
    [Fact]
    public async Task OutboxDiscard_OfAPendingLeasedOrPublishedMessage_LeavesItUnchanged()
    {
        await using var harness = await HarnessAsync();
        var message = Message();
        await EnqueueCommittedAsync(harness, message);
        await AssertUntouchedAsync("lease_token IS NULL AND dispatched_at IS NULL");

        // The claim is committed while its publication runs.
        var publisher = new BlockedPublisher();
        var dispatch = harness
            .Dispatcher(publisher)
            .DispatchAsync(await harness.DispatchConnectionAsync(), 1, Token);
        await publisher.Entered.WaitAsync(Token);
        await AssertUntouchedAsync("lease_token IS NOT NULL");

        publisher.Release();
        Assert.Equal(new OutboxDispatchResult(1, 0, 0), await dispatch);
        await AssertUntouchedAsync("dispatched_at IS NOT NULL");

        async Task AssertUntouchedAsync(string state)
        {
            Assert.Equal(1L, await CountAsync(harness, harness.OutboxTable, state));
            object[] before = await ReadOutboxStateAsync(harness);
            long revision = await RevisionAsync(harness, harness.OutboxTable, message.MessageId);

            Assert.Equal(
                DeadLetterDiscardResult.NotApplied,
                await DiscardAsync(harness, message.MessageId, revision)
            );
            Assert.Equal(before, await ReadOutboxStateAsync(harness));
        }
    }

    [Fact]
    public async Task InboxDiscard_OfAPendingOrProcessedDelivery_LeavesItUnchanged()
    {
        await using var harness = await HarnessAsync();
        var message = Incoming();
        await DeadLetterAsync(harness, "billing.refused", message);
        var letter = await InboxLetterAsync(harness, message.MessageId);
        Assert.Equal(
            DeadLetterRedriveResult.Redriven,
            await ReadAsync(harness, transaction =>
                harness.InboxDeadLetters.RedriveAsync(
                    transaction,
                    Subscription,
                    Producer,
                    message.MessageId,
                    letter.ReceiptId,
                    letter.Revision,
                    Token
                )
            )
        );
        await AssertUntouchedAsync("processed_at IS NULL AND dead_lettered_at IS NULL");

        Assert.Equal(
            new InboxProcessingResult(1, 0),
            await StepAsync(harness, harness.Processor(), new RecordingHandler<TStore>())
        );
        await AssertUntouchedAsync("processed_at IS NOT NULL");

        async Task AssertUntouchedAsync(string state)
        {
            long revision = await RevisionAsync(harness, harness.InboxTable, message.MessageId);

            Assert.Equal(
                DeadLetterDiscardResult.NotApplied,
                await DiscardAsync(harness, letter with { Revision = revision })
            );
            Assert.Equal(1L, await CountAsync(harness, harness.InboxTable, state));
            Assert.Equal(
                revision,
                await RevisionAsync(harness, harness.InboxTable, message.MessageId)
            );
        }
    }

    [Fact]
    public async Task Discards_RolledBackByTheCaller_KeepBothDeadLetters()
    {
        await using var harness = await HarnessAsync();
        var outgoing = Message();
        var incoming = Incoming();
        await DeadLetterAsync(harness, "billing.refused", outgoing);
        await DeadLetterAsync(harness, "billing.refused", incoming);
        var message = await OutboxLetterAsync(harness, outgoing.MessageId);
        var delivery = await InboxLetterAsync(harness, incoming.MessageId);

        // Disposed without a commit.
        await using (var transaction = await harness.BeginAsync())
        {
            Assert.Equal(
                DeadLetterDiscardResult.Discarded,
                await harness.OutboxDeadLetters.DiscardAsync(
                    transaction.Transaction,
                    Route,
                    message.MessageId,
                    message.Revision,
                    Token
                )
            );
            Assert.Equal(
                DeadLetterDiscardResult.Discarded,
                await harness.InboxDeadLetters.DiscardAsync(
                    transaction.Transaction,
                    Subscription,
                    Producer,
                    delivery.MessageId,
                    delivery.ReceiptId,
                    delivery.Revision,
                    Token
                )
            );
            foreach (string table in new[] { harness.OutboxTable, harness.InboxTable })
                Assert.Equal(
                    0L,
                    await CountAsync(harness, table, transaction: transaction.Transaction)
                );
        }

        Assert.Equal(message, await OutboxLetterAsync(harness, message.MessageId));
        Assert.Equal(delivery, await InboxLetterAsync(harness, delivery.MessageId));
    }

    // Intake recognizes a repeat by the stored row, which the discard deletes. The new receipt reaches
    // the discarded one's revision, so only its ID tells the two apart.
    [Fact]
    public async Task Delivery_RedeliveredAfterItsDiscard_IsQueuedAgainUnderANewReceipt()
    {
        await using var harness = await HarnessAsync();
        var message = Incoming();
        await DeadLetterAsync(harness, "billing.refused", message);
        var discarded = await InboxLetterAsync(harness, message.MessageId);
        Assert.Equal(
            InboxReceiveResult.AlreadyReceived,
            await ReceiveCommittedAsync(harness, message)
        );
        Assert.Equal(DeadLetterDiscardResult.Discarded, await DiscardAsync(harness, discarded));

        Assert.Equal(InboxReceiveResult.Queued, await ReceiveCommittedAsync(harness, message));
        Assert.Equal(
            new InboxProcessingResult(0, 1),
            await StepAsync(
                harness,
                harness.Processor(new InboxPolicy<TStore>("billing.refused")),
                new RecordingHandler<TStore> { Failing = true }
            )
        );

        var again = await InboxLetterAsync(harness, message.MessageId);
        Assert.Equal(discarded.Revision, again.Revision);
        Assert.NotEqual(discarded.ReceiptId, again.ReceiptId);
        Assert.Equal(DeadLetterDiscardResult.NotApplied, await DiscardAsync(harness, discarded));
        Assert.Equal(DeadLetterDiscardResult.Discarded, await DiscardAsync(harness, again));
    }

    private static Task<DeadLetterDiscardResult> DiscardAsync(
        StorageHarness<TStore> harness,
        Guid messageId,
        long revision,
        string route = Route
    ) =>
        ReadAsync(harness, transaction =>
            harness.OutboxDeadLetters.DiscardAsync(transaction, route, messageId, revision, Token)
        );

    private static Task<DeadLetterDiscardResult> DiscardAsync(
        StorageHarness<TStore> harness,
        InboxDeadLetter letter
    ) =>
        ReadAsync(harness, transaction =>
            harness.InboxDeadLetters.DiscardAsync(
                transaction,
                letter.SubscriptionKey,
                letter.ProducerKey,
                letter.MessageId,
                letter.ReceiptId,
                letter.Revision,
                Token
            )
        );

    private static async Task<OutboxDeadLetter> OutboxLetterAsync(
        StorageHarness<TStore> harness,
        Guid messageId
    ) =>
        Assert.IsType<OutboxDeadLetter>(
            await ReadAsync(harness, transaction =>
                harness.OutboxDeadLetters.GetAsync(transaction, Route, messageId, Token)
            )
        );

    private static async Task<InboxDeadLetter> InboxLetterAsync(
        StorageHarness<TStore> harness,
        Guid messageId
    ) =>
        Assert.IsType<InboxDeadLetter>(
            await ReadAsync(harness, transaction =>
                harness.InboxDeadLetters.GetAsync(
                    transaction,
                    Subscription,
                    Producer,
                    messageId,
                    Token
                )
            )
        );

    private static async Task<long> RevisionAsync(
        StorageHarness<TStore> harness,
        string table,
        Guid messageId
    ) =>
        Convert.ToInt64(
            (await RowAsync(harness, table, messageId, "revision"))[0],
            System.Globalization.CultureInfo.InvariantCulture
        );
}
