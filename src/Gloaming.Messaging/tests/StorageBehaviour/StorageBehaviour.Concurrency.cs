namespace Gloaming.Messaging.StorageBehaviour;

// Concurrent writers: dispatchers, processing steps, intakes and producers on their own
// connections share one table.
public abstract partial class StorageBehaviour<TStore>
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APublisherThatOutlivesItsLeaseKeepsItsClaimUntilAReclaim(bool lateFailure)
    {
        await using var harness = await HarnessAsync();
        var message = Message();
        await using (var transaction = await harness.BeginAsync())
        {
            await harness.Outbox.EnqueueAsync(transaction.Transaction, message, Token);
            await transaction.CommitAsync();
        }

        var late = new BlockedPublisher(lateFailure);
        var dispatch = harness
            .Dispatcher(late, new DeadLetterEveryOutboxFailure())
            .DispatchNextAsync(await harness.DispatchConnectionAsync(), Token);
        try
        {
            await late.Entered.WaitAsync(TimeSpan.FromSeconds(10), Token);
            // Expiry permits a successor, but none claims: the token still fences the outcome to
            // this claim, so the late outcome is recorded.
            await harness.ExpireOutboxLeaseAsync(message.MessageId);
            late.Release();
            Assert.Equal(
                lateFailure ? OutboxDispatchResult.FailureRecorded : OutboxDispatchResult.Published,
                await dispatch.WaitAsync(TimeSpan.FromSeconds(10), Token)
            );
        }
        finally
        {
            late.Release();
        }

        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.OutboxTable,
                lateFailure
                    ? "dead_lettered_at IS NOT NULL AND dispatched_at IS NULL AND lease_token IS NULL AND attempts = 1 AND failure_count = 1"
                    : "dispatched_at IS NOT NULL AND dead_lettered_at IS NULL AND lease_token IS NULL AND attempts = 1 AND failure_count = 0"
            )
        );
        var publisher = new RecordingPublisher();
        Assert.Equal(
            OutboxDispatchResult.NoWork,
            await harness
                .Dispatcher(publisher)
                .DispatchNextAsync(await harness.DispatchConnectionAsync(), Token)
        );
        Assert.Empty(publisher.Messages);
    }

    [Fact]
    public async Task DispatchSkipsAnOpenProducersMessagesWithoutWaitingForIt()
    {
        await using var harness = await HarnessAsync();
        Assert.SkipUnless(
            harness.ConcurrentWriters,
            "A single-writer database cannot dispatch while a producer's transaction is open."
        );
        var committed = Message();
        await using (var transaction = await harness.BeginAsync())
        {
            await harness.Outbox.EnqueueAsync(transaction.Transaction, committed, Token);
            await transaction.CommitAsync();
        }

        await using var producer = await harness.BeginAsync();
        var pending = Message();
        await harness.Outbox.EnqueueAsync(producer.Transaction, pending, Token);

        var publisher = new RecordingPublisher();
        var dispatcher = harness.Dispatcher(publisher);
        var connection = await harness.DispatchConnectionAsync();
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(Token);
        bound.CancelAfter(TimeSpan.FromSeconds(10));
        Assert.Equal(
            OutboxDispatchResult.Published,
            await dispatcher.DispatchNextAsync(connection, bound.Token)
        );
        Assert.Equal(
            OutboxDispatchResult.NoWork,
            await dispatcher.DispatchNextAsync(connection, bound.Token)
        );

        await producer.CommitAsync();
        Assert.Equal(
            OutboxDispatchResult.Published,
            await dispatcher.DispatchNextAsync(connection, bound.Token)
        );
        Assert.Equal(
            [committed.MessageId, pending.MessageId],
            publisher.Messages.Select(message => message.MessageId)
        );
    }

    [Fact]
    public async Task ConcurrentIntakesOfOneIdentityQueueItOnce()
    {
        const int rounds = 8;
        const int intakes = 4;
        await using var harness = await HarnessAsync();
        Assert.SkipUnless(
            harness.ConcurrentWriters,
            "A single-writer database runs one intake at a time."
        );
        for (int round = 0; round < rounds; round++)
        {
            var message = Incoming();
            var transactions = new StorageTransaction[intakes];
            for (int index = 0; index < intakes; index++)
                transactions[index] = await harness.BeginAsync();

            // Every intake starts together, so they race to the same absent identity.
            using var start = new Barrier(intakes);
            var results = await Task.WhenAll(
                transactions.Select(transaction =>
                    Task.Run(
                        async () =>
                        {
                            start.SignalAndWait(Token);
                            var result = await harness.Inbox.ReceiveAsync(
                                transaction.Transaction,
                                Subscription,
                                message,
                                Token
                            );
                            await transaction.CommitAsync();
                            return result;
                        },
                        Token
                    )
                )
            );
            foreach (var transaction in transactions)
                await transaction.DisposeAsync();

            Assert.Equal(1, results.Count(result => result == InboxReceiveResult.Queued));
            Assert.Equal(
                intakes - 1,
                results.Count(result => result == InboxReceiveResult.AlreadyReceived)
            );
        }

        Assert.Equal((long)rounds, await CountAsync(harness, harness.InboxTable));
    }

    [Fact]
    public async Task ConcurrentDispatchersPublishEachMessageOnceAndShareTheBacklog()
    {
        const int messages = 200;
        const int workers = 4;
        await using var harness = await HarnessAsync();
        await using (var transaction = await harness.BeginAsync())
        {
            for (int index = 0; index < messages; index++)
                await harness.Outbox.EnqueueAsync(transaction.Transaction, Message(), Token);
            await transaction.CommitAsync();
        }

        var publisher = new RecordingPublisher();
        var dispatcher = harness.Dispatcher(publisher);
        var connections = new System.Data.Common.DbConnection[workers];
        for (int worker = 0; worker < workers; worker++)
            connections[worker] = await harness.DispatchConnectionAsync();

        // Every worker starts together, so a worker that publishes nothing was starved by the
        // claim, not by a late start.
        var published = new int[workers];
        using var start = new Barrier(workers);
        await Task.WhenAll(
            Enumerable
                .Range(0, workers)
                .Select(worker =>
                    Task.Run(
                        async () =>
                        {
                            start.SignalAndWait(Token);
                            while (
                                await dispatcher.DispatchNextAsync(connections[worker], Token)
                                == OutboxDispatchResult.Published
                            )
                                published[worker]++;
                        },
                        Token
                    )
                )
        );

        Assert.Equal(messages, publisher.Messages.Count);
        Assert.Equal(
            messages,
            publisher.Messages.Select(message => message.MessageId).Distinct().Count()
        );
        Assert.Equal(messages, published.Sum());
        Assert.Equal(
            (long)messages,
            await CountAsync(
                harness,
                harness.OutboxTable,
                "dispatched_at IS NOT NULL AND lease_token IS NULL AND attempts = 1"
            )
        );
        if (harness.ConcurrentWriters)
            Assert.True(
                published.All(count => count > 0),
                $"Each worker should publish some messages; published [{string.Join(", ", published)}]."
            );
    }

    [Fact]
    public async Task ConcurrentProcessingStepsSkipADeliveryAnotherStepHolds()
    {
        await using var harness = await HarnessAsync();
        Assert.SkipUnless(
            harness.ConcurrentWriters,
            "A single-writer database runs one processing step at a time."
        );
        var held = Incoming();
        var next = Incoming();
        foreach (var message in new[] { held, next })
        {
            await using var transaction = await harness.BeginAsync();
            await harness.Inbox.ReceiveAsync(transaction.Transaction, Subscription, message, Token);
            await transaction.CommitAsync();
        }

        var processor = harness.Processor();
        var blocking = new BlockingHandler(harness);
        await using var holding = await harness.BeginAsync();
        var holdingStep = processor.ProcessNextAsync(
            holding.Transaction,
            Subscription,
            blocking,
            Token
        );
        try
        {
            Assert.Equal(
                held.MessageId,
                (await blocking.Entered.WaitAsync(TimeSpan.FromSeconds(10), Token)).MessageId
            );

            var handler = new InvoiceHandler(harness);
            await using (var other = await harness.BeginAsync())
            {
                Assert.Equal(
                    InboxProcessingResult.Processed,
                    await processor.ProcessNextAsync(
                        other.Transaction,
                        Subscription,
                        handler,
                        Token
                    )
                );
                await other.CommitAsync();
            }
            Assert.Equal(next.MessageId, Assert.Single(handler.Handled).MessageId);

            await using (var idle = await harness.BeginAsync())
            {
                Assert.Equal(
                    InboxProcessingResult.NoWork,
                    await processor.ProcessNextAsync(idle.Transaction, Subscription, handler, Token)
                );
                await idle.CommitAsync();
            }
        }
        finally
        {
            blocking.Release();
        }

        Assert.Equal(
            InboxProcessingResult.Processed,
            await holdingStep.WaitAsync(TimeSpan.FromSeconds(10), Token)
        );
        await holding.CommitAsync();
        Assert.Equal(2L, await CountAsync(harness, harness.InboxTable, "processed_at IS NOT NULL"));
        Assert.Equal(2L, await CountAsync(harness, harness.InvoiceTable));
    }

    // Writes the invoice, then waits for the test while its step holds the delivery.
    private sealed class BlockingHandler(StorageHarness<TStore> harness) : IInboxHandler<TStore>
    {
        private readonly IInboxHandler<TStore> writer = harness.InvoiceHandler();
        private readonly TaskCompletionSource<IncomingMessage> entered = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly TaskCompletionSource release = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        public Task<IncomingMessage> Entered => entered.Task;

        public void Release() => release.TrySetResult();

        public async Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken)
        {
            await writer.HandleAsync(delivery, cancellationToken);
            entered.SetResult(delivery.Message);
            await release.Task.WaitAsync(cancellationToken);
        }
    }
}
