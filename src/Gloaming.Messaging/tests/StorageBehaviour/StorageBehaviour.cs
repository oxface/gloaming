using System.Collections.Concurrent;
using System.Text.Json;

namespace Gloaming.Messaging.StorageBehaviour;

// The outbox and inbox behaviours every storage path keeps. A suite derives this class once and
// supplies the harness; xUnit runs the inherited facts under the derived class's name. The
// caller owns every connection and transaction, and nothing is registered.
public abstract partial class StorageBehaviour<TStore>
{
    protected const string Route = "billing.invoiced";
    protected const string Subscription = "billing";
    protected const string Producer = "orders";

    protected static CancellationToken Token => TestContext.Current.CancellationToken;

    // A fresh database with the outbox, inbox and invoices tables.
    protected abstract Task<StorageHarness<TStore>> HarnessAsync();

    [Fact]
    public async Task EnqueueJoinsTheCallersTransactionAndDispatchPublishesTheCommittedMessageOnce()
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

        var committed = Message();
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
            OutboxDispatchResult.Published,
            await dispatcher.DispatchNextAsync(connection, Token)
        );
        Assert.Equal(
            OutboxDispatchResult.NoWork,
            await dispatcher.DispatchNextAsync(connection, Token)
        );

        var published = Assert.Single(publisher.Messages);
        Assert.Equal(committed.MessageId, published.MessageId);
        Assert.Equal(Route, published.RouteKey);
        Assert.Equal(7, published.Payload.GetProperty("amount").GetInt32());
        Assert.Equal(
            1L,
            await CountAsync(harness, harness.OutboxTable, "dispatched_at IS NOT NULL")
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompetingDispatchersRespectTheActiveClaimAndFenceLatePublishers(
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
        var winner = new BlockedPublisher(fails: false);
        var probe = new RecordingPublisher();
        var probeDispatcher = harness.Dispatcher(probe);
        var timeout = TimeSpan.FromSeconds(10);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(timeout);
        var staleDispatch = harness
            .Dispatcher(old, new DeadLetterEveryOutboxFailure())
            .DispatchNextAsync(oldConnection, deadline.Token);
        Task<OutboxDispatchResult>? winningDispatch = null;
        try
        {
            Assert.Equal(
                message.MessageId,
                (await old.Entered.WaitAsync(deadline.Token)).MessageId
            );
            Assert.Equal(
                OutboxDispatchResult.NoWork,
                await probeDispatcher.DispatchNextAsync(probeConnection, deadline.Token)
            );

            await harness.ExpireOutboxLeaseAsync(message.MessageId);
            winningDispatch = harness
                .Dispatcher(winner)
                .DispatchNextAsync(newConnection, deadline.Token);
            Assert.Equal(
                message.MessageId,
                (await winner.Entered.WaitAsync(deadline.Token)).MessageId
            );

            // Do this before the winner completes: a completed-row predicate alone cannot fence
            // the stale publisher while a new lease is active.
            var winningClaim = await ReadOutboxStateAsync(harness);
            old.Release();
            Assert.Equal(OutboxDispatchResult.ClaimLost, await staleDispatch);
            Assert.Equal(winningClaim, await ReadOutboxStateAsync(harness));
            Assert.Equal(
                OutboxDispatchResult.NoWork,
                await probeDispatcher.DispatchNextAsync(probeConnection, deadline.Token)
            );

            winner.Release();
            Assert.Equal(OutboxDispatchResult.Published, await winningDispatch);
            Assert.Equal(
                OutboxDispatchResult.NoWork,
                await probeDispatcher.DispatchNextAsync(probeConnection, deadline.Token)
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
    public async Task AFailedPublicationIsDeadLetteredRetriedObservedAndDeletedWhenCompleted()
    {
        await using var harness = await HarnessAsync();
        var message = Message();
        await using (var transaction = await harness.BeginAsync())
        {
            await harness.Outbox.EnqueueAsync(transaction.Transaction, message, Token);
            await transaction.CommitAsync();
        }

        var publisher = new RecordingPublisher { Failing = true };
        var dispatcher = harness.Dispatcher(publisher, new DeadLetterEveryOutboxFailure());
        var connection = await harness.DispatchConnectionAsync();
        Assert.Equal(
            OutboxDispatchResult.FailureRecorded,
            await dispatcher.DispatchNextAsync(connection, Token)
        );
        Assert.Equal(
            OutboxDispatchResult.NoWork,
            await dispatcher.DispatchNextAsync(connection, Token)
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
            Assert.Equal(
                OutboxRetryResult.Retried,
                await harness.OutboxDeadLetters.RetryAsync(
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
            OutboxDispatchResult.Published,
            await dispatcher.DispatchNextAsync(connection, Token)
        );
        Assert.Equal(message.MessageId, Assert.Single(publisher.Messages).MessageId);

        DateTimeOffset cutoff = await CutoffAfterCompletedWorkAsync(harness);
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

    [Fact]
    public async Task IntakeDeduplicatesAndProcessingCommitsTheHandlersWriteWithTheCompletion()
    {
        await using var harness = await HarnessAsync();
        var incoming = Incoming();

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
        var handler = new InvoiceHandler(harness);
        await using (var transaction = await harness.BeginAsync())
        {
            Assert.Equal(
                InboxProcessingResult.Processed,
                await processor.ProcessNextAsync(
                    transaction.Transaction,
                    Subscription,
                    handler,
                    Token
                )
            );
            await transaction.CommitAsync();
        }
        await using (var transaction = await harness.BeginAsync())
        {
            Assert.Equal(
                InboxProcessingResult.NoWork,
                await processor.ProcessNextAsync(
                    transaction.Transaction,
                    Subscription,
                    handler,
                    Token
                )
            );
            await transaction.CommitAsync();
        }

        Assert.Equal(incoming.MessageId, Assert.Single(handler.Handled).MessageId);
        Assert.Equal(1L, await CountAsync(harness, harness.InvoiceTable));
        Assert.Equal(1L, await CountAsync(harness, harness.InboxTable, "processed_at IS NOT NULL"));
    }

    // A plain handler that writes, sees its token cancelled and still returns normally has an
    // outcome: the step completes the delivery with the write. Only EfInboxHandler refuses to
    // save after cancellation, so only its step rolls back.
    [Fact]
    public async Task APlainHandlerThatReturnsAfterCancellationIsProcessedWithItsWrite()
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

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var handler = new CancelledAfterWriteHandler(harness.InvoiceHandler(), cancellation);
        await using (var transaction = await harness.BeginAsync())
        {
            Assert.Equal(
                InboxProcessingResult.Processed,
                await harness
                    .Processor()
                    .ProcessNextAsync(
                        transaction.Transaction,
                        Subscription,
                        handler,
                        cancellation.Token
                    )
            );
            await transaction.CommitAsync();
        }

        Assert.True(handler.ObservedCancellation);
        Assert.Equal(1L, await CountAsync(harness, harness.InvoiceTable));
        Assert.Equal(1L, await CountAsync(harness, harness.InboxTable, "processed_at IS NOT NULL"));
    }

    [Fact]
    public async Task ConflictingIntakeLeavesTheOriginalEnvelopePending()
    {
        await using var harness = await HarnessAsync();
        var original = Incoming();
        var changed = new IncomingMessage(
            original.MessageId,
            original.ProducerKey,
            original.MessageName,
            original.SchemaVersion,
            JsonSerializer.SerializeToElement(new { amount = 99 }),
            original.TenantKey
        );
        Assert.Equal(InboxReceiveResult.Queued, await ReceiveAsync(original));

        // Deliberately finish this caller-owned transaction. Rolling it back could mask an
        // incorrect overwrite or second insert made before the conflict was reported.
        await using (var transaction = await harness.BeginAsync())
        {
            var conflict = await Assert.ThrowsAsync<InboxMessageConflictException>(() =>
                harness.Inbox.ReceiveAsync(transaction.Transaction, Subscription, changed, Token)
            );
            Assert.Equal(Subscription, conflict.SubscriptionKey);
            Assert.Equal(original.MessageId, conflict.MessageId);
            await transaction.CommitAsync();
        }

        Assert.Equal(InboxReceiveResult.AlreadyReceived, await ReceiveAsync(original));
        Assert.Equal(1L, await CountAsync(harness, harness.InboxTable));
        var handler = new InvoiceHandler(harness);
        await using (var transaction = await harness.BeginAsync())
        {
            Assert.Equal(
                InboxProcessingResult.Processed,
                await harness
                    .Processor()
                    .ProcessNextAsync(transaction.Transaction, Subscription, handler, Token)
            );
            await transaction.CommitAsync();
        }

        var retained = Assert.Single(handler.Handled);
        Assert.Equal(original.MessageId, retained.MessageId);
        Assert.Equal(7, retained.Payload.GetProperty("amount").GetInt32());

        async Task<InboxReceiveResult> ReceiveAsync(IncomingMessage message)
        {
            await using var transaction = await harness.BeginAsync();
            var result = await harness.Inbox.ReceiveAsync(
                transaction.Transaction,
                Subscription,
                message,
                Token
            );
            await transaction.CommitAsync();
            return result;
        }
    }

    [Fact]
    public async Task AFailedHandlerLeavesNoWriteAndIsDeadLetteredRetriedProcessedAndDeleted()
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

        var processor = harness.Processor(new DeadLetterEveryInboxFailure());
        var handler = new InvoiceHandler(harness) { Failing = true };
        await using (var transaction = await harness.BeginAsync())
        {
            Assert.Equal(
                InboxProcessingResult.FailureRecorded,
                await processor.ProcessNextAsync(
                    transaction.Transaction,
                    Subscription,
                    handler,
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
                InboxRetryResult.Retried,
                await harness.InboxDeadLetters.RetryAsync(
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
                InboxProcessingResult.Processed,
                await processor.ProcessNextAsync(
                    transaction.Transaction,
                    Subscription,
                    handler,
                    Token
                )
            );
            await transaction.CommitAsync();
        }
        Assert.Equal(1L, await CountAsync(harness, harness.InvoiceTable));

        DateTimeOffset cutoff = await CutoffAfterCompletedWorkAsync(harness);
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

    // A store has one inbox failure policy; it tells subscriptions apart by the key it receives.
    [Fact]
    public async Task OneInboxFailurePolicyClassifiesEachSubscriptionByItsKey()
    {
        await using var harness = await HarnessAsync();
        string[] subscriptions = [Subscription, "billing.audit"];
        await using (var transaction = await harness.BeginAsync())
        {
            foreach (string subscription in subscriptions)
                await harness.Inbox.ReceiveAsync(
                    transaction.Transaction,
                    subscription,
                    Incoming(),
                    Token
                );
            await transaction.CommitAsync();
        }

        var processor = harness.Processor(new DeadLetterBySubscription());
        var handler = new InvoiceHandler(harness) { Failing = true };
        foreach (string subscription in subscriptions)
        {
            await using var transaction = await harness.BeginAsync();
            Assert.Equal(
                InboxProcessingResult.FailureRecorded,
                await processor.ProcessNextAsync(
                    transaction.Transaction,
                    subscription,
                    handler,
                    Token
                )
            );
            await transaction.CommitAsync();
        }

        await using (var transaction = await harness.BeginAsync())
        {
            foreach (string subscription in subscriptions)
            {
                var letter = Assert.Single(
                    (
                        await harness.InboxDeadLetters.ListAsync(
                            transaction.Transaction,
                            subscription,
                            Producer,
                            new(),
                            Token
                        )
                    ).Items
                );
                Assert.Equal($"{subscription}.failed", letter.LastFailureCode);
            }
            await transaction.RollbackAsync();
        }
    }

    private static async Task<object[]> ReadOutboxStateAsync(StorageHarness<TStore> harness)
    {
        await using var command = harness.Reads.CreateCommand();
        command.CommandText = $"""
            SELECT lease_token, lease_until, attempts, revision, available_at, dispatched_at,
                dead_lettered_at, failure_count, failures_since_redrive, last_failed_at, last_failure_code
            FROM {harness.OutboxTable}
            """;
        await using var reader = await command.ExecuteReaderAsync(Token);
        Assert.True(await reader.ReadAsync(Token));
        var values = new object[reader.FieldCount];
        reader.GetValues(values);
        Assert.False(await reader.ReadAsync(Token));
        return values;
    }

    // A retention cutoff strictly after every completion committed before the call. Retention
    // deletes only work completed strictly before its cutoff, and a database clock advances in
    // steps (SQL Server's SYSDATETIMEOFFSET() by about 4 ms): read straight after a completion,
    // it can still return the completion's own time. So wait on the database clock until it
    // passes the first reading, which no completion before the call can be later than.
    private static async Task<DateTimeOffset> CutoffAfterCompletedWorkAsync(
        StorageHarness<TStore> harness
    )
    {
        DateTimeOffset completedBy = await harness.DatabaseNowAsync();
        DateTimeOffset cutoff;
        do cutoff = await harness.DatabaseNowAsync();
        while (cutoff <= completedBy);

        return cutoff;
    }

    // Only the harness's quoted table names and this file's fixed predicates are concatenated.
    private static async Task<long> CountAsync(
        StorageHarness<TStore> harness,
        string table,
        string? where = null
    )
    {
        await using var command = harness.Reads.CreateCommand();
        command.CommandText =
            "SELECT count(*) FROM " + table + (where is null ? "" : " WHERE " + where);
        return Convert.ToInt64(
            await command.ExecuteScalarAsync(Token),
            System.Globalization.CultureInfo.InvariantCulture
        );
    }

    private static JsonElement Amount() => JsonSerializer.SerializeToElement(new { amount = 7 });

    private static OutgoingMessage Message() =>
        new(Guid.NewGuid(), Route, Route, 1, Amount(), "tenant-alpha");

    private static IncomingMessage Incoming() =>
        new(Guid.NewGuid(), Producer, "orders.placed", 1, Amount(), "tenant-alpha");

    private sealed class RecordingPublisher : IMessagePublisher
    {
        public ConcurrentQueue<OutgoingMessage> Messages { get; } = new();
        public bool Failing { get; set; }

        public Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken)
        {
            if (Failing)
                throw new InvalidOperationException("The broker refused the message.");
            Messages.Enqueue(message);
            return Task.CompletedTask;
        }
    }

    private sealed class BlockedPublisher(bool fails) : IMessagePublisher
    {
        private readonly TaskCompletionSource<OutgoingMessage> entered = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly TaskCompletionSource release = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        public Task<OutgoingMessage> Entered => entered.Task;

        public void Release() => release.TrySetResult();

        public async Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken)
        {
            entered.SetResult(message);
            await release.Task.WaitAsync(cancellationToken);
            if (fails)
                throw new InvalidOperationException("The stale publisher failed.");
        }
    }

    // Records each delivery the harness's handler wrote and, when failing, throws after its write.
    private sealed class InvoiceHandler(StorageHarness<TStore> harness) : IInboxHandler<TStore>
    {
        private readonly IInboxHandler<TStore> writer = harness.InvoiceHandler();

        public List<IncomingMessage> Handled { get; } = [];
        public bool Failing { get; set; }

        public async Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken)
        {
            await writer.HandleAsync(delivery, cancellationToken);
            if (Failing)
                throw new InvalidOperationException("The invoice could not be issued.");

            Handled.Add(delivery.Message);
        }
    }

    // Writes through the harness's handler, cancels the step's token and returns normally.
    private sealed class CancelledAfterWriteHandler(
        IInboxHandler<TStore> writer,
        CancellationTokenSource cancellation
    ) : IInboxHandler<TStore>
    {
        public bool ObservedCancellation { get; private set; }

        public async Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken)
        {
            await writer.HandleAsync(delivery, cancellationToken);
            await cancellation.CancelAsync();
            ObservedCancellation = cancellationToken.IsCancellationRequested;
        }
    }

    private sealed class DeadLetterEveryOutboxFailure : IOutboxFailurePolicy<TStore>
    {
        public OutboxFailureDecision Decide(OutboxFailure failure) =>
            new OutboxFailureDecision.DeadLetter("billing.publish-failed");
    }

    private sealed class DeadLetterEveryInboxFailure : IInboxFailurePolicy<TStore>
    {
        public InboxFailureDecision Decide(InboxFailure failure) =>
            new InboxFailureDecision.DeadLetter("billing.handler-failed");
    }

    private sealed class DeadLetterBySubscription : IInboxFailurePolicy<TStore>
    {
        public InboxFailureDecision Decide(InboxFailure failure) =>
            new InboxFailureDecision.DeadLetter($"{failure.SubscriptionKey}.failed");
    }
}
