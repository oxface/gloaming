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
            OutboxDispatchResult.FailureRecorded,
            await dispatcher.DispatchNextAsync(connection, Token)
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
            OutboxDispatchResult.Published,
            await dispatcher.DispatchNextAsync(connection, Token)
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
            OutboxDispatchResult.FailureRecorded,
            await dispatcher.DispatchNextAsync(connection, Token)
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
