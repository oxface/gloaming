namespace Gloaming.Messaging.StorageBehaviour;

// What a processing step of several deliveries takes from the queue, and what it leaves in the
// caller's transaction for each. What open steps take beside each other is in
// InboxCompetitionBehaviour.
public abstract class InboxProcessingBehaviour<TStore> : StorageSuite<TStore>
{
    private const string PendingAndUncharged =
        "processed_at IS NULL AND dead_lettered_at IS NULL AND failure_count = 0 AND revision = 0";

    // A fresh database with the outbox, inbox and invoices tables.
    protected abstract Task<StorageHarness<TStore>> HarnessAsync();

    // The queue holds, beside the four eligible deliveries, one of each kind that is not. Nothing
    // of them is taken, also when the step may take more than there are.
    [Theory]
    [InlineData(1, 1)]
    [InlineData(3, 3)]
    [InlineData(100, 4)]
    public async Task ProcessingStep_OverMixedDeliveries_ProcessesTheFirstEligibleInQueueOrder(
        int batchSize,
        int taken
    )
    {
        await using var harness = await HarnessAsync();
        var processed = Incoming();
        await ReceiveCommittedAsync(harness, processed);
        Assert.Equal(
            new InboxProcessingResult(1, 0),
            await StepAsync(harness, harness.Processor(), new RecordingHandler<TStore>())
        );
        await DeadLetterAsync(harness, "billing.refused", Incoming());
        await ReceiveCommittedAsync(harness, Incoming(), "shipping");
        var now = await harness.DatabaseNowAsync();
        await ReceiveAtAsync(harness, now.AddHours(1));
        // Stored in another order than they became available.
        var third = await ReceiveAtAsync(harness, now.AddMinutes(-2));
        var first = await ReceiveAtAsync(harness, now.AddMinutes(-4));
        var fourth = await ReceiveAtAsync(harness, now.AddMinutes(-1));
        var second = await ReceiveAtAsync(harness, now.AddMinutes(-3));

        var handler = new RecordingHandler<TStore>();
        Assert.Equal(
            new InboxProcessingResult(taken, 0),
            await BatchAsync(harness, handler, batchSize)
        );

        Guid[] queue = [first, second, third, fourth];
        Assert.Equal(queue.Take(taken), handler.Handled.Select(message => message.MessageId));
        Assert.Equal(
            new InboxProcessingResult(4 - taken, 0),
            await BatchAsync(harness, new RecordingHandler<TStore>(), 100)
        );
        Assert.Equal(
            new InboxProcessingResult(0, 0),
            await BatchAsync(harness, new RecordingHandler<TStore>(), 100)
        );
    }

    // Two handlers fail after their write and one row is unreadable. Each failure takes back its
    // own delivery's write alone, and one commit keeps every outcome. The failures may be retried
    // at once, which is the next step's work.
    [Fact]
    public async Task ProcessingStep_WithFailedAndUnreadableDeliveries_CommitsEachOutcomeAndRunsEachOnce()
    {
        await using var harness = await HarnessAsync();
        var queue = await ReceiveInOrderAsync(harness, 6);
        Guid[] failing = [queue[1], queue[4]];
        await harness.SetAsync(harness.InboxTable, queue[2], "message_name = ''");
        List<Guid> called = [];
        var handler = new InvoiceHandler<TStore>(harness)
        {
            AfterWrite = (delivery, _) =>
            {
                called.Add(delivery.Message.MessageId);
                return failing.Contains(delivery.Message.MessageId)
                    ? Task.FromException(new IOException("refused"))
                    : Task.CompletedTask;
            },
        };

        Assert.Equal(new InboxProcessingResult(3, 3), await BatchAsync(harness, handler, 10));

        Assert.Equal([queue[0], queue[1], queue[3], queue[4], queue[5]], called);
        Assert.Equal(3L, await CountAsync(harness, harness.InvoiceTable));
        Assert.Equal(
            3L,
            await CountAsync(
                harness,
                harness.InboxTable,
                "processed_at IS NOT NULL AND failure_count = 0 AND revision = 1"
            )
        );
        Assert.Equal(
            2L,
            await CountAsync(
                harness,
                harness.InboxTable,
                "processed_at IS NULL AND dead_lettered_at IS NULL AND failure_count = 1 AND revision = 1 AND last_failure_code = 'processing-failed'"
            )
        );
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.InboxTable,
                "dead_lettered_at IS NOT NULL AND failure_count = 1 AND last_failure_code = 'materialization-failed'"
            )
        );

        called.Clear();
        Assert.Equal(new InboxProcessingResult(0, 2), await BatchAsync(harness, handler, 10));
        Assert.Equal(failing.Order(), called.Order());
    }

    [Fact]
    public async Task ProcessingStep_RolledBackByItsCaller_LeavesNoOutcome()
    {
        await using var harness = await HarnessAsync();
        var queue = await ReceiveInOrderAsync(harness, 3);
        var handler = FailingFor(harness, queue[1], new IOException("refused"));

        await using (var transaction = await harness.BeginAsync())
        {
            Assert.Equal(
                new InboxProcessingResult(2, 1),
                await harness
                    .Processor()
                    .ProcessAsync(transaction.Transaction, Subscription, handler, 10, Token)
            );
            await transaction.RollbackAsync();
        }

        Assert.Equal(3L, await CountAsync(harness, harness.InboxTable, PendingAndUncharged));
        Assert.Equal(0L, await CountAsync(harness, harness.InvoiceTable));
    }

    // The second handler sees its token cancelled and returns all the same, so its delivery has an
    // outcome. The third never starts.
    [Fact]
    public async Task ProcessingStep_CancelledBetweenTwoHandlers_ReturnsTheFinishedOutcomes()
    {
        await using var harness = await HarnessAsync();
        var queue = await ReceiveInOrderAsync(harness, 3);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var handler = new InvoiceHandler<TStore>(harness)
        {
            AfterWrite = (delivery, _) =>
                delivery.Message.MessageId == queue[1]
                    ? cancellation.CancelAsync()
                    : Task.CompletedTask,
        };

        Assert.Equal(
            new InboxProcessingResult(2, 0),
            await BatchAsync(harness, handler, 10, cancellation.Token)
        );

        Assert.Equal(queue[..2], handler.Handled.Select(message => message.MessageId));
        Assert.Equal(2L, await CountAsync(harness, harness.InvoiceTable));
        Assert.Equal(1L, await CountAsync(harness, harness.InboxTable, PendingAndUncharged));
    }

    [Fact]
    public async Task ProcessingStep_CancelledInsideAHandler_ThrowsAndChargesNothing()
    {
        await using var harness = await HarnessAsync();
        var queue = await ReceiveInOrderAsync(harness, 3);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var handler = new InvoiceHandler<TStore>(harness)
        {
            AfterWrite = async (delivery, token) =>
            {
                if (delivery.Message.MessageId != queue[1])
                    return;

                await cancellation.CancelAsync();
                token.ThrowIfCancellationRequested();
            },
        };

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            BatchAsync(harness, handler, 10, cancellation.Token)
        );

        Assert.Equal(cancellation.Token, cancelled.CancellationToken);
        Assert.Equal(3L, await CountAsync(harness, harness.InboxTable, PendingAndUncharged));
        Assert.Equal(0L, await CountAsync(harness, harness.InvoiceTable));
    }

    // A handler that ends the transaction ends the step, which names its delivery. A rollback takes
    // the outcomes before it along; a commit keeps them, with the writes of the handler itself.
    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    public async Task ProcessingStep_WhoseHandlerEndsTheTransaction_NamesItsDeliveryAndRunsNoOther(
        int position,
        bool commits
    )
    {
        await using var harness = await HarnessAsync();
        var queue = await ReceiveInOrderAsync(harness, 3);
        List<Guid> called = [];
        var handler = new InvoiceHandler<TStore>(harness)
        {
            AfterWrite = async (delivery, _) =>
            {
                called.Add(delivery.Message.MessageId);
                if (delivery.Message.MessageId != queue[position])
                    return;

                if (commits)
                    await delivery.Transaction.CommitAsync(Token);
                else
                    await delivery.Transaction.RollbackAsync(Token);
            },
        };

        await using (var transaction = await harness.BeginAsync())
        {
            var failure = await Assert.ThrowsAsync<InboxFailureAccountingException>(() =>
                harness
                    .Processor()
                    .ProcessAsync(transaction.Transaction, Subscription, handler, 10, Token)
            );
            Assert.Equal(queue[position], failure.MessageId);
        }

        Assert.Equal(queue[..(position + 1)], called);
        int kept = commits ? position : 0;
        Assert.Equal(
            (long)kept,
            await CountAsync(harness, harness.InboxTable, "processed_at IS NOT NULL")
        );
        Assert.Equal(3L - kept, await CountAsync(harness, harness.InboxTable, PendingAndUncharged));
        Assert.Equal(commits ? position + 1L : 0L, await CountAsync(harness, harness.InvoiceTable));
    }

    [Fact]
    public async Task ProcessingStep_WhosePolicyThrows_NamesTheDeliveryAndRunsNoOther()
    {
        await using var harness = await HarnessAsync();
        var queue = await ReceiveInOrderAsync(harness, 3);
        var processing = new IOException("refused");
        var classification = new InvalidOperationException("classification failed");
        var handler = FailingFor(harness, queue[1], processing);

        await using (var transaction = await harness.BeginAsync())
        {
            var failure = await Assert.ThrowsAsync<InboxFailureAccountingException>(() =>
                harness
                    .Processor(new InboxPolicy<TStore>(_ => throw classification))
                    .ProcessAsync(transaction.Transaction, Subscription, handler, 10, Token)
            );
            Assert.Equal(queue[1], failure.MessageId);
            Assert.Same(processing, failure.ProcessingFailure);
            Assert.Same(classification, failure.AccountingFailure);
            await transaction.RollbackAsync();
        }

        Assert.Equal(queue[0], Assert.Single(handler.Handled).MessageId);
        Assert.Equal(3L, await CountAsync(harness, harness.InboxTable, PendingAndUncharged));
        Assert.Equal(0L, await CountAsync(harness, harness.InvoiceTable));
    }

    private static InvoiceHandler<TStore> FailingFor(
        StorageHarness<TStore> harness,
        Guid messageId,
        Exception failure
    ) =>
        new(harness)
        {
            AfterWrite = (delivery, _) =>
                delivery.Message.MessageId == messageId
                    ? Task.FromException(failure)
                    : Task.CompletedTask,
        };

    // One step in its own transaction, committed when it returns a result.
    private static async Task<InboxProcessingResult> BatchAsync(
        StorageHarness<TStore> harness,
        IInboxHandler<TStore> handler,
        int batchSize,
        CancellationToken? token = null
    )
    {
        await using var transaction = await harness.BeginAsync();
        var result = await harness
            .Processor()
            .ProcessAsync(
                transaction.Transaction,
                Subscription,
                handler,
                batchSize,
                token ?? Token
            );
        await transaction.CommitAsync();
        return result;
    }
}
