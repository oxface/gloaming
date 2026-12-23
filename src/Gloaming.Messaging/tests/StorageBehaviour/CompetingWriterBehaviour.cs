namespace Gloaming.Messaging.StorageBehaviour;

// What two writers do to each other while both transactions are open: they skip, wait for or fence
// one another. Only a database with concurrent writers can run these, so SQL Server's and
// PostgreSQL's suites derive this class; what a second writer meets on SQLite is in
// SingleWriterTests. The class stands beside StorageBehaviour instead of deriving from it, so a
// suite can run it alone in a mode that changes nothing for one session at a time.
public abstract class CompetingWriterBehaviour<TStore> : StorageSuite<TStore>
{
    // A fresh database with the outbox, inbox and invoices tables.
    protected abstract Task<ServerStorageHarness<TStore>> HarnessAsync();

    [Fact]
    public async Task UncommittedMessage_OnDispatch_IsSkippedWithoutWaitingAndPublishedAfterCommit()
    {
        await using var harness = await HarnessAsync();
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

    // Operations that must not wait for a running handler: a redelivery of the held message, intake
    // of another identity, another step, an operator's retry and retention. Intake can lock the key
    // range up to the next identity, so the held identity's only neighbours are "order", which is
    // stored beside the open step and sorts just before it, and identities that sort after it.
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
                    harness.InboxDeadLetters.RetryAsync(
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

    [Fact]
    public async Task Dispatchers_ConcurrentOnOneBacklog_ShareItAndPublishEachMessageOnce()
    {
        await using var harness = await HarnessAsync();

        int[] published = await DispatchConcurrentlyAsync(harness);

        Assert.True(
            published.All(count => count > 0),
            $"Each worker should publish some messages; published [{string.Join(", ", published)}]."
        );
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

    // Completion and failure accounting are fenced by the lease token alone. A finishing statement
    // that waits on another transaction's lock must evaluate the token on the row that transaction
    // commits, not on the version current when it started: a successor's claim fences the outcome,
    // an expired lease does not. The other transaction ends the lease itself, so nothing waits for
    // the clock.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task PublicationOutcome_WaitingOnAnotherTransaction_IsFencedOnlyByASuccessorsClaim(
        bool publicationFails,
        bool successorClaims
    )
    {
        await using var harness = await HarnessAsync();
        var message = Message();
        await EnqueueCommittedAsync(harness, message);
        var successor = Guid.NewGuid();
        await using var held = await harness.BeginAsync();
        // Read before the attempt starts: the wait below polls on the same connection.
        var now = await harness.DatabaseNowAsync();
        var publisher = new RecordingPublisher
        {
            Failing = publicationFails,
            OnPublish = (_, _) =>
                harness.SetAsync(
                    harness.OutboxTable,
                    message.MessageId,
                    successorClaims
                        ? $"lease_token = '{successor:D}', lease_until = @at, attempts = attempts + 1, revision = revision + 1"
                        : "lease_until = @at",
                    now.AddMinutes(successorClaims ? 1 : -1),
                    held.Transaction
                ),
        };

        var attempt = harness
            .Dispatcher(publisher, new OutboxPolicy<TStore>("billing.refused"))
            .DispatchNextAsync(await harness.DispatchConnectionAsync(), Token);
        await harness.WaitForBlockedSessionAsync();
        Assert.False(attempt.IsCompleted);
        await held.CommitAsync();

        Assert.Equal(
            successorClaims ? OutboxDispatchResult.ClaimLost
                : publicationFails ? OutboxDispatchResult.FailureRecorded
                : OutboxDispatchResult.Published,
            await attempt.WaitAsync(TimeSpan.FromSeconds(10), Token)
        );
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.OutboxTable,
                successorClaims
                        ? $"attempts = 2 AND failure_count = 0 AND dispatched_at IS NULL AND dead_lettered_at IS NULL AND lease_token = '{successor:D}'"
                    : publicationFails
                        ? "attempts = 1 AND failure_count = 1 AND dead_lettered_at IS NOT NULL AND lease_token IS NULL"
                    : "attempts = 1 AND failure_count = 0 AND dispatched_at IS NOT NULL AND lease_token IS NULL"
            )
        );
    }
}
