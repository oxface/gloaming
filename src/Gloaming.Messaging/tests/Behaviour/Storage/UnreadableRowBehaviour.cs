namespace Gloaming.Messaging.StorageBehaviour;

// What either store does with a retained row that forms no envelope.
public abstract class UnreadableRowBehaviour<TStore> : StorageSuite<TStore>
{
    // A fresh database with the outbox, inbox and invoices tables.
    protected abstract Task<StorageHarness<TStore>> HarnessAsync();

    // Only another writer can retain what current admission rejects.
    private static readonly Dictionary<string, string> Defects = new()
    {
        ["name"] = "message_name = ''",
        ["depth"] = $"payload = '{new string('[', 70)}{new string(']', 70)}'",
    };

    private const string Envelope =
        "message_name, schema_version, payload, tenant_key, correlation_id, causation_id, trace_parent, trace_state";

    // The row is dead-lettered under the fixed technical code, without the publisher or the policy
    // seeing it and without holding up the message behind it. An operator's redrive without a
    // repair ends the same way.
    [Theory]
    [InlineData("name")]
    [InlineData("depth")]
    public async Task OutboxDispatch_UnreadableMessage_DeadLettersItWithoutBlockingLaterWork(
        string defect
    )
    {
        await using var harness = await HarnessAsync();
        var unreadable = Message();
        var later = Message();
        await EnqueueCommittedAsync(harness, unreadable, later);
        await harness.SetAsync(
            harness.OutboxTable,
            unreadable.MessageId,
            Defects[defect] + ", available_at = @at",
            (await harness.DatabaseNowAsync()).AddMinutes(-1)
        );
        object[] retained = await RowAsync(
            harness,
            harness.OutboxTable,
            unreadable.MessageId,
            Envelope
        );
        var publisher = new RecordingPublisher();
        var dispatcher = harness.Dispatcher(
            publisher,
            new OutboxPolicy<TStore>(_ => throw new InvalidOperationException("must not run"))
        );
        var connection = await harness.DispatchConnectionAsync();

        Assert.Equal(
            new OutboxDispatchResult(0, 1, 0),
            await dispatcher.DispatchAsync(connection, 1, Token)
        );
        Assert.Empty(publisher.Messages);
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.OutboxTable,
                "dead_lettered_at IS NOT NULL AND lease_token IS NULL AND attempts = 1 AND revision = 2 AND failure_count = 1 AND failures_since_redrive = 1"
            )
        );
        Assert.Equal(
            retained,
            await RowAsync(harness, harness.OutboxTable, unreadable.MessageId, Envelope)
        );
        Assert.Equal(
            new OutboxDispatchResult(1, 0, 0),
            await dispatcher.DispatchAsync(connection, 1, Token)
        );
        Assert.Equal(later.MessageId, Assert.Single(publisher.Messages).MessageId);

        await using (var transaction = await harness.BeginAsync())
        {
            var letter = Assert.Single(
                (
                    await harness.OutboxDeadLetters.ListAsync(
                        transaction.Transaction,
                        Route,
                        new() { FailureCode = MessagingFailureCodes.MaterializationFailed },
                        Token
                    )
                ).Items
            );
            Assert.Equal(unreadable.MessageId, letter.MessageId);
            Assert.Equal(
                DeadLetterRedriveResult.Redriven,
                await harness.OutboxDeadLetters.RedriveAsync(
                    transaction.Transaction,
                    Route,
                    letter.MessageId,
                    letter.Revision,
                    Token
                )
            );
            await transaction.CommitAsync();
        }

        Assert.Equal(
            new OutboxDispatchResult(0, 1, 0),
            await dispatcher.DispatchAsync(connection, 1, Token)
        );
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.OutboxTable,
                "dead_lettered_at IS NOT NULL AND attempts = 2 AND revision = 5 AND failure_count = 2 AND failures_since_redrive = 1 AND redrive_count = 1"
            )
        );
        Assert.Single(publisher.Messages);
    }

    // The claim stays committed, so it excludes the unreadable row while the next one is
    // published.
    [Fact]
    public async Task UnreadableMessage_WhenAccountingFails_KeepsItsClaimWhileLaterWorkProceeds()
    {
        await using var harness = await HarnessAsync();
        var unreadable = Message();
        var later = Message();
        await EnqueueCommittedAsync(harness, unreadable, later);
        await harness.SetAsync(
            harness.OutboxTable,
            unreadable.MessageId,
            Defects["depth"] + ", available_at = @at",
            (await harness.DatabaseNowAsync()).AddMinutes(-1)
        );
        await harness.RefuseWritesUnlessAsync(harness.OutboxTable, "failure_count = 0");
        var publisher = new RecordingPublisher();
        var dispatcher = harness.Dispatcher(publisher);
        var connection = await harness.DispatchConnectionAsync();

        var unconfirmed = await Assert.ThrowsAsync<OutboxOutcomeNotConfirmedException>(() =>
            dispatcher.DispatchAsync(connection, 1, Token)
        );

        var failure = Assert.Single(unconfirmed.AccountingFailures);
        Assert.Equal(unreadable.MessageId, failure.MessageId);
        Assert.True(failure.RetainedEnvelopeUnreadable);
        Assert.IsAssignableFrom<System.Text.Json.JsonException>(failure.PublicationFailure);
        AssertRefusedWrite(harness, failure.AccountingFailure);
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.OutboxTable,
                "lease_token IS NOT NULL AND attempts = 1 AND failure_count = 0 AND dead_lettered_at IS NULL"
            )
        );
        Assert.Equal(
            new OutboxDispatchResult(1, 0, 0),
            await dispatcher.DispatchAsync(connection, 1, Token)
        );
        Assert.Equal(later.MessageId, Assert.Single(publisher.Messages).MessageId);
    }

    // No local work ran before an unreadable row's accounting, so it has no savepoint rollback.
    [Fact]
    public async Task UnreadableDelivery_WhenAccountingFails_KeepsTheProcessingErrorAndStaysUncharged()
    {
        await using var harness = await HarnessAsync();
        var message = Incoming();
        await ReceiveCommittedAsync(harness, message);
        await harness.SetAsync(harness.InboxTable, message.MessageId, "correlation_id = ''");
        await harness.RefuseWritesUnlessAsync(harness.InboxTable, "failure_count = 0");
        var handler = new RecordingHandler<TStore>();
        var processor = harness.Processor(
            new InboxPolicy<TStore>(_ => throw new InvalidOperationException("must not run"))
        );

        var failure = await Assert.ThrowsAsync<InboxFailureAccountingException>(() =>
            StepAsync(harness, processor, handler)
        );

        Assert.Equal(Subscription, failure.SubscriptionKey);
        Assert.Equal(Producer, failure.ProducerKey);
        Assert.Equal(message.MessageId, failure.MessageId);
        Assert.True(failure.RetainedEnvelopeUnreadable);
        Assert.IsType<ArgumentException>(failure.ProcessingFailure);
        Assert.Same(failure.ProcessingFailure, failure.InnerException);
        AssertRefusedWrite(harness, failure.AccountingFailure);
        Assert.Empty(handler.Handled);
        await AssertPendingAndUnchargedAsync(harness);
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.InboxTable,
                "correlation_id = '' AND failures_since_redrive = 0"
            )
        );
    }

    [Theory]
    [InlineData("name")]
    [InlineData("depth")]
    public async Task ProcessingStep_UnreadableDelivery_DeadLettersItWithoutBlockingLaterWork(
        string defect
    )
    {
        await using var harness = await HarnessAsync();
        var unreadable = Incoming();
        var later = Incoming();
        await ReceiveCommittedAsync(harness, unreadable);
        await ReceiveCommittedAsync(harness, later);
        await harness.SetAsync(
            harness.InboxTable,
            unreadable.MessageId,
            Defects[defect] + ", available_at = @at",
            (await harness.DatabaseNowAsync()).AddMinutes(-1)
        );
        object[] retained = await RowAsync(
            harness,
            harness.InboxTable,
            unreadable.MessageId,
            Envelope
        );
        var handler = new RecordingHandler<TStore>();
        var processor = harness.Processor(
            new InboxPolicy<TStore>(_ => throw new InvalidOperationException("must not run"))
        );

        Assert.Equal(
            InboxProcessingResult.FailureRecorded,
            await StepAsync(harness, processor, handler)
        );
        Assert.Empty(handler.Handled);
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.InboxTable,
                "dead_lettered_at IS NOT NULL AND revision = 1 AND failure_count = 1 AND failures_since_redrive = 1"
            )
        );
        Assert.Equal(
            retained,
            await RowAsync(harness, harness.InboxTable, unreadable.MessageId, Envelope)
        );
        Assert.Equal(InboxProcessingResult.Processed, await StepAsync(harness, processor, handler));
        Assert.Equal(later.MessageId, Assert.Single(handler.Handled).MessageId);

        await using (var transaction = await harness.BeginAsync())
        {
            var letter = Assert.Single(
                (
                    await harness.InboxDeadLetters.ListAsync(
                        transaction.Transaction,
                        Subscription,
                        Producer,
                        new() { FailureCode = MessagingFailureCodes.MaterializationFailed },
                        Token
                    )
                ).Items
            );
            Assert.Equal(unreadable.MessageId, letter.MessageId);
            Assert.Equal(
                DeadLetterRedriveResult.Redriven,
                await harness.InboxDeadLetters.RedriveAsync(
                    transaction.Transaction,
                    Subscription,
                    Producer,
                    letter.MessageId,
                    letter.ReceiptId,
                    letter.Revision,
                    Token
                )
            );
            await transaction.CommitAsync();
        }

        // Without a policy the default would retry a handler's failure; this one still stops.
        Assert.Equal(
            InboxProcessingResult.FailureRecorded,
            await StepAsync(harness, harness.Processor(), handler)
        );
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.InboxTable,
                "dead_lettered_at IS NOT NULL AND revision = 3 AND failure_count = 2 AND failures_since_redrive = 1 AND redrive_count = 1"
            )
        );
        Assert.Single(handler.Handled);
    }
}
