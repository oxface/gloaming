using System.Data.SqlTypes;

namespace Gloaming.Messaging.StorageBehaviour;

// What inbox operations do to each other while their transactions are open: a step skips a held
// delivery, an intake waits for another intake of the same identity, and nothing else waits. As
// with OutboxCompetitionBehaviour, only a database with concurrent writers can run these.
public abstract class InboxCompetitionBehaviour<TStore> : StorageSuite<TStore>
{
    // A fresh database with the outbox, inbox and invoices tables.
    protected abstract Task<ServerStorageHarness<TStore>> HarnessAsync();

    [Fact]
    public async Task Intakes_ConcurrentForOneIdentity_QueueItOnce()
    {
        const int rounds = 8;
        const int intakes = 4;
        await using var harness = await HarnessAsync();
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
    public async Task ProcessingStep_BesideAStepHoldingADelivery_SkipsItAndTakesTheNext()
    {
        await using var harness = await HarnessAsync();
        var held = Incoming();
        var next = Incoming();
        foreach (var message in new[] { held, next })
        {
            await using var transaction = await harness.BeginAsync();
            await harness.Inbox.ReceiveAsync(transaction.Transaction, Subscription, message, Token);
            await transaction.CommitAsync();
        }

        // Two deliveries can be stored at the same time, and a step promises no order between them.
        await harness.SetAsync(
            harness.InboxTable,
            held.MessageId,
            "available_at = @at",
            (await harness.DatabaseNowAsync()).AddMinutes(-1)
        );

        var processor = harness.Processor();
        var blocking = new BlockingHandler<TStore>(harness);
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

            var handler = new InvoiceHandler<TStore>(harness);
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

    // Each open transaction holds what it took, so the next one passes those deliveries without
    // waiting and takes the following ones, and the last finds fewer than it asked for.
    [Fact]
    public async Task LockStep_BesideOpenBatches_TakesTheNextDeliveriesOfTheQueue()
    {
        await using var harness = await HarnessAsync();
        var start = (await harness.DatabaseNowAsync()).AddMinutes(-10);
        List<Guid> queue = [];
        for (int index = 0; index < 5; index++)
        {
            var message = Incoming();
            await ReceiveCommittedAsync(harness, message);
            await harness.SetAsync(
                harness.InboxTable,
                message.MessageId,
                "available_at = @at",
                start.AddMinutes(index)
            );
            queue.Add(message.MessageId);
        }

        await using var first = await harness.BeginAsync();
        await using var second = await harness.BeginAsync();
        await using var third = await harness.BeginAsync();
        Assert.Equal(queue[..2], await LockAsync(first));
        Assert.Equal(queue[2..4], await LockAsync(second));
        Assert.Equal(queue[4..], await LockAsync(third));

        Task<IReadOnlyList<Guid>> LockAsync(StorageTransaction transaction) =>
            InboxLockStep
                .LockAsync(
                    harness.Processor(),
                    transaction.Transaction,
                    Subscription,
                    batchSize: 2,
                    Token
                )
                .WaitAsync(TimeSpan.FromSeconds(10), Token);
    }

    // Operations that must not wait for a running handler: a redelivery of the held message, intake
    // of another identity, another step, an operator's redrive and retention. Intake can lock the
    // key range up to the next identity, so the held identity's only neighbours are "order", which
    // is stored beside the open step and sorts just before it, and identities that sort after it.
    [Fact]
    public async Task InboxOperations_BesideAnOpenProcessingStep_CompleteWithoutWaiting()
    {
        const string after = "payments";
        await using var harness = await HarnessAsync();
        var processed = Incoming(after);
        await ReceiveCommittedAsync(harness, processed);
        Assert.Equal(
            InboxProcessingResult.Processed,
            await StepAsync(harness, harness.Processor(), new RecordingHandler<TStore>())
        );
        var cutoff = await harness.CutoffAfterCompletedWorkAsync();
        var deadLettered = Incoming(after);
        await DeadLetterAsync(harness, "billing.refused", deadLettered);
        var letter = await ReadAsync(harness, transaction =>
            harness.InboxDeadLetters.GetAsync(
                transaction,
                Subscription,
                after,
                deadLettered.MessageId,
                Token
            )
        );
        Assert.NotNull(letter);
        await ReceiveCommittedAsync(harness, Incoming(after));
        var held = Incoming();
        await ReceiveCommittedAsync(harness, held);
        await harness.SetAsync(
            harness.InboxTable,
            held.MessageId,
            "available_at = @at",
            (await harness.DatabaseNowAsync()).AddHours(-1)
        );

        // An operation that waits for the step is cancelled, which fails the step, and has ended
        // before the harness is disposed.
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var handler = new InvoiceHandler<TStore>(harness)
        {
            AfterWrite = (delivery, _) =>
            {
                bound.CancelAfter(TimeSpan.FromSeconds(10));
                return RunTheOthersAsync(delivery);
            },
        };
        Assert.Equal(
            InboxProcessingResult.Processed,
            await StepAsync(harness, harness.Processor(), handler)
        );
        Assert.Equal(held.MessageId, Assert.Single(handler.Handled).MessageId);

        async Task RunTheOthersAsync(InboxDelivery delivery)
        {
            Assert.Equal(held.MessageId, delivery.Message.MessageId);
            Assert.Equal(
                InboxReceiveResult.AlreadyReceived,
                await ReceiveCommittedAsync(harness, held, token: bound.Token)
            );
            Assert.Equal(
                InboxReceiveResult.Queued,
                await ReceiveCommittedAsync(harness, Incoming("order"), token: bound.Token)
            );
            Assert.Equal(
                InboxProcessingResult.FailureRecorded,
                await StepAsync(
                    harness,
                    harness.Processor(new InboxPolicy<TStore>("billing.refused")),
                    new RecordingHandler<TStore> { Failing = true },
                    bound.Token
                )
            );
            Assert.Equal(
                DeadLetterRedriveResult.Redriven,
                await ReadAsync(harness, transaction =>
                    harness.InboxDeadLetters.RedriveAsync(
                        transaction,
                        Subscription,
                        after,
                        deadLettered.MessageId,
                        letter.ReceiptId,
                        letter.Revision,
                        bound.Token
                    )
                )
            );
            Assert.Equal(
                1,
                await ReadAsync(harness, transaction =>
                    harness.DeleteProcessedAsync(
                        transaction,
                        Subscription,
                        after,
                        cutoff,
                        bound.Token
                    )
                )
            );
        }
    }

    // A second intake of an uncommitted identity waits for the first: it reports the first's
    // commit, or queues the delivery itself after the first's rollback.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Intake_IdentityOfAnOpenIntake_FollowsItsCommitOrQueuesAfterItsRollback(
        bool firstCommits
    )
    {
        await using var harness = await HarnessAsync();
        var message = Incoming();
        await using var first = await harness.BeginAsync();
        await using var second = await harness.BeginAsync();
        Assert.Equal(
            InboxReceiveResult.Queued,
            await harness.Inbox.ReceiveAsync(first.Transaction, Subscription, message, Token)
        );

        var waiting = harness.Inbox.ReceiveAsync(second.Transaction, Subscription, message, Token);
        await harness.WaitForBlockedSessionAsync();
        Assert.False(waiting.IsCompleted);
        if (firstCommits)
            await first.CommitAsync();
        else
            await first.RollbackAsync();

        Assert.Equal(
            firstCommits ? InboxReceiveResult.AlreadyReceived : InboxReceiveResult.Queued,
            await waiting.WaitAsync(TimeSpan.FromSeconds(10), Token)
        );
        await second.CommitAsync();
        Assert.Equal(1L, await CountAsync(harness, harness.InboxTable));
    }

    // Two receivers hold the same deliveries, as after a rebalance, in opposite orders. An intake
    // waits for an open one of the same identity, so they deadlock unless both sort. The delivery
    // stored between the two keeps their key ranges apart where an intake locks one.
    [Fact]
    public async Task Intakes_OfTheSameDeliveriesInKeyOrder_StoreEachDeliveryOnce()
    {
        await using var harness = await HarnessAsync();
        await using (var bound = await harness.BeginAsync())
        {
            await ReceiveOnAsync(bound, Incoming("orders-2"));
            await bound.CommitAsync();
        }

        IncomingMessage[] held = [Incoming("orders"), Incoming("payments")];
        var forward = InKeyOrder(held);
        var backward = InKeyOrder(held.Reverse());
        await using var first = await harness.BeginAsync();
        await using var second = await harness.BeginAsync();
        Assert.Equal(InboxReceiveResult.Queued, await ReceiveOnAsync(first, forward[0]));
        var waiting = ReceiveOnAsync(second, backward[0]);
        await Task.WhenAny(waiting, harness.WaitForBlockedSessionAsync());

        var results = await Task.WhenAll(FinishFirstAsync(), FinishSecondAsync())
            .WaitAsync(TimeSpan.FromSeconds(30), Token);

        Assert.Equal([InboxReceiveResult.Queued], results[0]);
        Assert.Equal(
            [InboxReceiveResult.AlreadyReceived, InboxReceiveResult.AlreadyReceived],
            results[1]
        );
        Assert.Equal(3L, await CountAsync(harness, harness.InboxTable));

        async Task<InboxReceiveResult[]> FinishFirstAsync()
        {
            var result = await ReceiveOnAsync(first, forward[1]);
            await first.CommitAsync();
            return [result];
        }

        async Task<InboxReceiveResult[]> FinishSecondAsync()
        {
            InboxReceiveResult[] each = [await waiting, await ReceiveOnAsync(second, backward[1])];
            await second.CommitAsync();
            return each;
        }

        Task<InboxReceiveResult> ReceiveOnAsync(
            StorageTransaction transaction,
            IncomingMessage message
        ) => harness.Inbox.ReceiveAsync(transaction.Transaction, Subscription, message, Token);

        static IncomingMessage[] InKeyOrder(IEnumerable<IncomingMessage> deliveries) =>
            [
                .. deliveries
                    .OrderBy(each => each.ProducerKey, StringComparer.Ordinal)
                    .ThenBy(each => new SqlGuid(each.MessageId)),
            ];
    }
}
