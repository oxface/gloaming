namespace Gloaming.Messaging.StorageBehaviour;

// What the stores do with what their caller brings: the transaction it begins, commits or rolls back,
// the connections it opens for dispatch, and its business writes beside a message and in a handler.
// Every way of calling the stores runs this class. A second run on a database, through an EF
// context or a sample's own code, derives only this one of the storage classes, because the other
// cases reach no code of the caller; the plain driver's run derives them all.
public abstract class CallerBehaviour<TStore> : StorageSuite<TStore>
{
    // A fresh database with the outbox, inbox and invoices tables.
    protected abstract Task<StorageHarness<TStore>> HarnessAsync();

    [Fact]
    public async Task OutboxMessage_EnqueuedOnCallerTransaction_IsPublishedOnceOnlyIfCommitted()
    {
        await using var harness = await HarnessAsync();

        var discarded = Message();
        await using (var transaction = await harness.BeginAsync())
        {
            await harness.IssueInvoiceAsync(transaction.Transaction, discarded);
            Assert.Equal(1L, await harness.PendingAsync(transaction.Transaction, Route));
            await transaction.RollbackAsync();
        }

        Assert.Equal(0L, await CountAsync(harness, harness.OutboxTable));
        Assert.Equal(0L, await CountAsync(harness, harness.InvoiceTable));

        var committed = new OutgoingMessage(
            Guid.NewGuid(),
            Route,
            "billing.invoice-issued",
            3,
            Amount(),
            "tenant-alpha",
            "conversation",
            "cause",
            "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01",
            "vendor=value"
        );
        await using (var transaction = await harness.BeginAsync())
        {
            await harness.IssueInvoiceAsync(transaction.Transaction, committed);
            await transaction.CommitAsync();
        }

        Assert.Equal(1L, await CountAsync(harness, harness.OutboxTable));
        Assert.Equal(1L, await CountAsync(harness, harness.InvoiceTable));

        var publisher = new RecordingPublisher();
        var dispatcher = harness.Dispatcher(publisher);
        var connection = await harness.DispatchConnectionAsync();
        Assert.Equal(
            new OutboxDispatchResult(1, 0, 0),
            await dispatcher.DispatchAsync(connection, 1, Token)
        );
        Assert.Equal(
            new OutboxDispatchResult(0, 0, 0),
            await dispatcher.DispatchAsync(connection, 1, Token)
        );

        var published = Assert.Single(publisher.Messages);
        Assert.Equal(committed.MessageId, published.MessageId);
        Assert.Equal(committed.RouteKey, published.RouteKey);
        Assert.Equal(committed.MessageName, published.MessageName);
        Assert.Equal(committed.SchemaVersion, published.SchemaVersion);
        Assert.Equal(committed.TenantKey, published.TenantKey);
        Assert.Equal(committed.CorrelationId, published.CorrelationId);
        Assert.Equal(committed.CausationId, published.CausationId);
        Assert.Equal(committed.TraceParent, published.TraceParent);
        Assert.Equal(committed.TraceState, published.TraceState);
        Assert.Equal(7, published.Payload.GetProperty("amount").GetInt32());
        Assert.Equal(
            1L,
            await CountAsync(harness, harness.OutboxTable, "dispatched_at IS NOT NULL")
        );
    }

    [Fact]
    public async Task OutboxMessage_WithAFailedPublication_IsDeadLetteredRedrivenPublishedAndDeleted()
    {
        await using var harness = await HarnessAsync();
        var message = Message();
        await using (var transaction = await harness.BeginAsync())
        {
            await harness.Outbox.EnqueueAsync(transaction.Transaction, message, Token);
            await transaction.CommitAsync();
        }

        var publisher = new RecordingPublisher { Failing = true };
        var dispatcher = harness.Dispatcher(
            publisher,
            new OutboxPolicy<TStore>("billing.publish-failed")
        );
        var connection = await harness.DispatchConnectionAsync();
        Assert.Equal(
            new OutboxDispatchResult(0, 1, 0),
            await dispatcher.DispatchAsync(connection, 1, Token)
        );
        Assert.Equal(
            new OutboxDispatchResult(0, 0, 0),
            await dispatcher.DispatchAsync(connection, 1, Token)
        );

        await using (var transaction = await harness.BeginAsync())
        {
            var letter = Assert.Single(
                (
                    await harness.OutboxDeadLetters.ListAsync(
                        transaction.Transaction,
                        Route,
                        new(),
                        Token
                    )
                ).Items
            );
            Assert.Equal(message.MessageId, letter.MessageId);
            Assert.Equal("billing.publish-failed", letter.LastFailureCode);
            Assert.Equal(1, letter.Attempts);
            Assert.Equal(1, letter.FailureCount);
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

        await using (var transaction = await harness.BeginAsync())
        {
            Assert.Equal(1L, await harness.PendingAsync(transaction.Transaction, Route));
            await transaction.CommitAsync();
        }

        publisher.Failing = false;
        Assert.Equal(
            new OutboxDispatchResult(1, 0, 0),
            await dispatcher.DispatchAsync(connection, 1, Token)
        );
        Assert.Equal(message.MessageId, Assert.Single(publisher.Messages).MessageId);

        DateTimeOffset cutoff = await harness.CutoffAfterCompletedWorkAsync();
        await using (var transaction = await harness.BeginAsync())
        {
            Assert.Equal(
                1,
                await harness.DeleteCompletedAsync(transaction.Transaction, Route, cutoff)
            );
            await transaction.RollbackAsync();
        }

        Assert.Equal(1L, await CountAsync(harness, harness.OutboxTable));
        await using (var transaction = await harness.BeginAsync())
        {
            Assert.Equal(
                1,
                await harness.DeleteCompletedAsync(transaction.Transaction, Route, cutoff)
            );
            await transaction.CommitAsync();
        }

        Assert.Equal(0L, await CountAsync(harness, harness.OutboxTable));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Claim_ContestedByOtherDispatchers_HoldsUntilExpiryAndFencesTheLateOutcome(
        bool lateFailure
    )
    {
        await using var harness = await HarnessAsync();
        var message = Message();
        await using (var transaction = await harness.BeginAsync())
        {
            await harness.Outbox.EnqueueAsync(transaction.Transaction, message, Token);
            await transaction.CommitAsync();
        }

        var oldConnection = await harness.DispatchConnectionAsync();
        var newConnection = await harness.DispatchConnectionAsync();
        var probeConnection = await harness.DispatchConnectionAsync();
        var old = new BlockedPublisher(lateFailure);
        var winner = new BlockedPublisher();
        var probe = new RecordingPublisher();
        var probeDispatcher = harness.Dispatcher(probe);
        var timeout = TimeSpan.FromSeconds(10);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(timeout);
        var staleDispatch = harness
            .Dispatcher(old, new OutboxPolicy<TStore>("billing.publish-failed"))
            .DispatchAsync(oldConnection, 1, deadline.Token);
        Task<OutboxDispatchResult>? winningDispatch = null;
        try
        {
            Assert.Equal(
                message.MessageId,
                (await old.Entered.WaitAsync(deadline.Token)).MessageId
            );
            Assert.Equal(
                new OutboxDispatchResult(0, 0, 0),
                await probeDispatcher.DispatchAsync(probeConnection, 1, deadline.Token)
            );

            await harness.ExpireOutboxLeaseAsync(message.MessageId);
            winningDispatch = harness
                .Dispatcher(winner)
                .DispatchAsync(newConnection, 1, deadline.Token);
            Assert.Equal(
                message.MessageId,
                (await winner.Entered.WaitAsync(deadline.Token)).MessageId
            );

            // Do this before the winner completes: a completed-row predicate alone cannot fence
            // the stale publisher while a new lease is active.
            var winningClaim = await ReadOutboxStateAsync(harness);
            old.Release();
            Assert.Equal(new OutboxDispatchResult(0, 0, 1), await staleDispatch);
            Assert.Equal(winningClaim, await ReadOutboxStateAsync(harness));
            Assert.Equal(
                new OutboxDispatchResult(0, 0, 0),
                await probeDispatcher.DispatchAsync(probeConnection, 1, deadline.Token)
            );

            winner.Release();
            Assert.Equal(new OutboxDispatchResult(1, 0, 0), await winningDispatch);
            Assert.Equal(
                new OutboxDispatchResult(0, 0, 0),
                await probeDispatcher.DispatchAsync(probeConnection, 1, deadline.Token)
            );
            Assert.Empty(probe.Messages);
            Assert.Equal(1L, await CountAsync(harness, harness.OutboxTable));
            Assert.Equal(
                1L,
                await CountAsync(
                    harness,
                    harness.OutboxTable,
                    "dispatched_at IS NOT NULL AND lease_token IS NULL AND attempts = 2 AND failure_count = 0"
                )
            );
        }
        finally
        {
            old.Release();
            winner.Release();
            await Task.WhenAll(staleDispatch, winningDispatch ?? Task.CompletedTask)
                .WaitAsync(timeout, CancellationToken.None);
        }
    }

    [Fact]
    public async Task Delivery_ReceivedTwice_IsQueuedOnceAndProcessedOnceWithTheHandlersWrite()
    {
        await using var harness = await HarnessAsync();
        var incoming = Incoming();

        // An intake is provisional until the caller commits it.
        await using (var transaction = await harness.BeginAsync())
        {
            Assert.Equal(
                InboxReceiveResult.Queued,
                await harness.Inbox.ReceiveAsync(
                    transaction.Transaction,
                    Subscription,
                    incoming,
                    Token
                )
            );
            await transaction.RollbackAsync();
        }

        Assert.Equal(0L, await CountAsync(harness, harness.InboxTable));
        await using (var transaction = await harness.BeginAsync())
        {
            Assert.Equal(
                InboxReceiveResult.Queued,
                await harness.Inbox.ReceiveAsync(
                    transaction.Transaction,
                    Subscription,
                    incoming,
                    Token
                )
            );
            await transaction.CommitAsync();
        }

        await using (var transaction = await harness.BeginAsync())
        {
            Assert.Equal(
                InboxReceiveResult.AlreadyReceived,
                await harness.Inbox.ReceiveAsync(
                    transaction.Transaction,
                    Subscription,
                    incoming,
                    Token
                )
            );
            await transaction.CommitAsync();
        }

        var processor = harness.Processor();
        var handler = new InvoiceHandler<TStore>(harness);
        await using (var transaction = await harness.BeginAsync())
        {
            Assert.Equal(
                new InboxProcessingResult(1, 0),
                await processor.ProcessAsync(
                    transaction.Transaction,
                    Subscription,
                    handler,
                    batchSize: 1,
                    Token
                )
            );
            await transaction.CommitAsync();
        }

        await using (var transaction = await harness.BeginAsync())
        {
            Assert.Equal(
                new InboxProcessingResult(0, 0),
                await processor.ProcessAsync(
                    transaction.Transaction,
                    Subscription,
                    handler,
                    batchSize: 1,
                    Token
                )
            );
            await transaction.CommitAsync();
        }

        Assert.Equal(incoming.MessageId, Assert.Single(handler.Handled).MessageId);
        Assert.Equal(1L, await CountAsync(harness, harness.InvoiceTable));
        Assert.Equal(1L, await CountAsync(harness, harness.InboxTable, "processed_at IS NOT NULL"));
    }

    [Fact]
    public async Task Delivery_WithAFailedHandler_KeepsNoWriteAndIsDeadLetteredRedrivenProcessedAndDeleted()
    {
        await using var harness = await HarnessAsync();
        var incoming = Incoming();
        await using (var transaction = await harness.BeginAsync())
        {
            await harness.Inbox.ReceiveAsync(
                transaction.Transaction,
                Subscription,
                incoming,
                Token
            );
            await transaction.CommitAsync();
        }

        var processor = harness.Processor(new InboxPolicy<TStore>("billing.handler-failed"));
        var handler = new InvoiceHandler<TStore>(harness) { Failing = true };
        await using (var transaction = await harness.BeginAsync())
        {
            Assert.Equal(
                new InboxProcessingResult(0, 1),
                await processor.ProcessAsync(
                    transaction.Transaction,
                    Subscription,
                    handler,
                    batchSize: 1,
                    Token
                )
            );
            await transaction.CommitAsync();
        }

        Assert.Equal(0L, await CountAsync(harness, harness.InvoiceTable));

        await using (var transaction = await harness.BeginAsync())
        {
            var letter = Assert.Single(
                (
                    await harness.InboxDeadLetters.ListAsync(
                        transaction.Transaction,
                        Subscription,
                        Producer,
                        new(),
                        Token
                    )
                ).Items
            );
            Assert.Equal("billing.handler-failed", letter.LastFailureCode);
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

        handler.Failing = false;
        await using (var transaction = await harness.BeginAsync())
        {
            Assert.Equal(
                new InboxProcessingResult(1, 0),
                await processor.ProcessAsync(
                    transaction.Transaction,
                    Subscription,
                    handler,
                    batchSize: 1,
                    Token
                )
            );
            await transaction.CommitAsync();
        }

        Assert.Equal(1L, await CountAsync(harness, harness.InvoiceTable));

        DateTimeOffset cutoff = await harness.CutoffAfterCompletedWorkAsync();
        await using (var transaction = await harness.BeginAsync())
        {
            Assert.Equal(
                1,
                await harness.DeleteProcessedAsync(
                    transaction.Transaction,
                    Subscription,
                    Producer,
                    cutoff
                )
            );
            await transaction.RollbackAsync();
        }

        Assert.Equal(1L, await CountAsync(harness, harness.InboxTable));
        await using (var transaction = await harness.BeginAsync())
        {
            Assert.Equal(
                1,
                await harness.DeleteProcessedAsync(
                    transaction.Transaction,
                    Subscription,
                    Producer,
                    cutoff
                )
            );
            await transaction.CommitAsync();
        }

        Assert.Equal(0L, await CountAsync(harness, harness.InboxTable));
    }

    [Fact]
    public async Task ProcessingStep_CancelledInHandler_StaysUnchargedAndRollsBackWithTheCallerTransaction()
    {
        await using var harness = await HarnessAsync();
        await ReceiveCommittedAsync(harness, Incoming());
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var handler = new InvoiceHandler<TStore>(harness)
        {
            AfterWrite = async (_, token) =>
            {
                await cancellation.CancelAsync();
                token.ThrowIfCancellationRequested();
            },
        };
        await using (var transaction = await harness.BeginAsync())
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                harness
                    .Processor()
                    .ProcessAsync(
                        transaction.Transaction,
                        Subscription,
                        handler,
                        batchSize: 1,
                        cancellation.Token
                    )
            );
            // What the step itself left, before the rollback would hide it.
            await AssertPendingAndUnchargedAsync(harness, transaction.Transaction);
            await transaction.RollbackAsync();
        }

        await AssertPendingAndUnchargedAsync(harness);
        Assert.Equal(0L, await CountAsync(harness, harness.InvoiceTable));
        handler.AfterWrite = null;
        Assert.Equal(
            new InboxProcessingResult(1, 0),
            await StepAsync(harness, harness.Processor(), handler)
        );
        Assert.Equal(1L, await CountAsync(harness, harness.InvoiceTable));
    }
}
