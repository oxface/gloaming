using System.Data.Common;
using System.Text.Json;
using Gloaming.Json;

namespace Gloaming.Messaging.StorageBehaviour;

// One identity rule on every database: a key means the same lane wherever it is stored, and a
// redelivery is compared as the same JSON value wherever it is retained.
public abstract class IdentityBehaviour<TStore> : StorageSuite<TStore>
{
    // A fresh database with the outbox, inbox and invoices tables.
    protected abstract Task<StorageHarness<TStore>> HarnessAsync();

    // Keys of the full 256 code units the rule admits work in every statement of every store.
    [Fact]
    public async Task Key_AtTheLengthLimit_IsAcceptedFromEnqueueAndIntakeThroughRetention()
    {
        await using var harness = await HarnessAsync();
        string route = new('r', TextAdmission.MaxLength);
        string subscription = new('s', TextAdmission.MaxLength);
        string producer = new('p', TextAdmission.MaxLength);
        var outgoing = new OutgoingMessage(Guid.NewGuid(), route, Route, 1, Amount());
        var incoming = new IncomingMessage(Guid.NewGuid(), producer, "orders.placed", 1, Amount());

        await using (var transaction = await harness.BeginAsync())
        {
            await harness.Outbox.EnqueueAsync(transaction.Transaction, outgoing, Token);
            Assert.Equal(
                InboxReceiveResult.Queued,
                await harness.Inbox.ReceiveAsync(
                    transaction.Transaction,
                    subscription,
                    incoming,
                    Token
                )
            );
            Assert.Equal(
                InboxReceiveResult.AlreadyReceived,
                await harness.Inbox.ReceiveAsync(
                    transaction.Transaction,
                    subscription,
                    incoming,
                    Token
                )
            );
            Assert.Equal(1L, await harness.PendingAsync(transaction.Transaction, route));
            await transaction.CommitAsync();
        }

        var publisher = new RecordingPublisher();
        Assert.Equal(
            new OutboxDispatchResult(1, 0, 0),
            await harness
                .Dispatcher(publisher)
                .DispatchAsync(await harness.DispatchConnectionAsync(), 1, Token)
        );
        Assert.Equal(route, Assert.Single(publisher.Messages).RouteKey);

        var handler = new RecordingHandler<TStore>();
        await using (var transaction = await harness.BeginAsync())
        {
            Assert.Equal(
                new InboxProcessingResult(1, 0),
                await harness
                    .Processor()
                    .ProcessAsync(
                        transaction.Transaction,
                        subscription,
                        handler,
                        batchSize: 1,
                        Token
                    )
            );
            await transaction.CommitAsync();
        }

        Assert.Equal(producer, Assert.Single(handler.Handled).ProducerKey);
        DateTimeOffset cutoff = await harness.CutoffAfterCompletedWorkAsync();
        await using (var transaction = await harness.BeginAsync())
        {
            Assert.Empty(
                (
                    await harness.OutboxDeadLetters.ListAsync(
                        transaction.Transaction,
                        route,
                        new(),
                        Token
                    )
                ).Items
            );
            Assert.Empty(
                (
                    await harness.InboxDeadLetters.ListAsync(
                        transaction.Transaction,
                        subscription,
                        producer,
                        new(),
                        Token
                    )
                ).Items
            );
            Assert.Equal(
                1,
                await harness.DeleteCompletedAsync(transaction.Transaction, route, cutoff)
            );
            Assert.Equal(
                1,
                await harness.DeleteProcessedAsync(
                    transaction.Transaction,
                    subscription,
                    producer,
                    cutoff
                )
            );
            await transaction.CommitAsync();
        }
    }

    // The database's own key refuses a second message under one ID: the store reports the driver's
    // error, and the business write beside it is still the caller's to roll back.
    [Fact]
    public async Task DuplicateMessageId_OnEnqueue_FailsAtTheDatabaseAndTheCallerCanRollBack()
    {
        await using var harness = await HarnessAsync();
        var original = Message();
        await EnqueueCommittedAsync(harness, original);

        await using (var transaction = await harness.BeginAsync())
        {
            var failure = await Assert.ThrowsAnyAsync<DbException>(() =>
                harness.IssueInvoiceAsync(
                    transaction.Transaction,
                    new(original.MessageId, "billing.replaced", Route, 1, Json("8"))
                )
            );
            Assert.True(harness.IsUniqueViolation(failure));
            await transaction.RollbackAsync();
        }

        Assert.Equal(0L, await CountAsync(harness, harness.InvoiceTable));
        Assert.Equal(1L, await CountAsync(harness, harness.OutboxTable));
        Assert.Equal(
            1L,
            await ReadAsync(harness, transaction => harness.PendingAsync(transaction, Route))
        );
    }

    // The receiver continues the sender's trace, so the handler gets both headers as they arrived.
    [Fact]
    public async Task TraceContext_OfADelivery_ReachesTheHandlerUnchanged()
    {
        const string parent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";
        const string state = "congo=t61rcWkgMzE,\trojo=00f067aa0ba902b7";
        await using var harness = await HarnessAsync();
        await ReceiveCommittedAsync(
            harness,
            new(
                Guid.NewGuid(),
                Producer,
                "orders.placed",
                1,
                Amount(),
                traceParent: parent,
                traceState: state
            )
        );

        var handler = new RecordingHandler<TStore>();
        Assert.Equal(
            new InboxProcessingResult(1, 0),
            await StepAsync(harness, harness.Processor(), handler)
        );
        var delivered = Assert.Single(handler.Handled);
        Assert.Equal((parent, state), (delivered.TraceParent, delivered.TraceState));
    }

    [Fact]
    public async Task Redelivery_WithAChangedPayload_ConflictsAndLeavesTheOriginalPending()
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
        var handler = new InvoiceHandler<TStore>(harness);
        await using (var transaction = await harness.BeginAsync())
        {
            Assert.Equal(
                new InboxProcessingResult(1, 0),
                await harness
                    .Processor()
                    .ProcessAsync(
                        transaction.Transaction,
                        Subscription,
                        handler,
                        batchSize: 1,
                        Token
                    )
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

    // A redelivery is the same delivery when its payload is the same JSON value: property order,
    // insignificant whitespace, string escapes and number spelling don't matter; array order and
    // values do. Another producer or subscription is another identity.
    [Fact]
    public async Task Redelivery_PayloadRespelledOrChanged_IsADuplicateOnlyForTheSameJsonValue()
    {
        await using var harness = await HarnessAsync();
        var original = Received(Guid.NewGuid(), """{"amount":7,"lines":[1,2],"currency":"EUR"}""");
        Assert.Equal(InboxReceiveResult.Queued, await ReceiveCommittedAsync(harness, original));

        foreach (
            string respelled in new[]
            {
                """{"currency":"EUR","lines":[1,2],"amount":7}""",
                """{ "amount" : 7 , "lines" : [ 1 , 2 ] , "currency" : "EUR" }""",
                """{"amount":7,"lines":[1,2],"currency":"\u0045U\u0052"}""",
                """{"amount":7.0,"lines":[1e0,0.2e1],"currency":"EUR"}""",
            }
        )
            Assert.Equal(
                InboxReceiveResult.AlreadyReceived,
                await ReceiveCommittedAsync(harness, Received(original.MessageId, respelled))
            );

        // The sign of a zero is spelling too.
        var zero = Received(Guid.NewGuid(), """{"amount":0}""");
        Assert.Equal(InboxReceiveResult.Queued, await ReceiveCommittedAsync(harness, zero));
        Assert.Equal(
            InboxReceiveResult.AlreadyReceived,
            await ReceiveCommittedAsync(harness, Received(zero.MessageId, """{"amount":-0}"""))
        );

        foreach (
            string changed in new[]
            {
                """{"amount":7,"lines":[2,1],"currency":"EUR"}""",
                """{"amount":7.5,"lines":[1,2],"currency":"EUR"}""",
                """{"amount":7,"lines":[1,2],"currency":"eur"}""",
                """{"amount":7,"lines":[1,2]}""",
            }
        )
            await Assert.ThrowsAsync<InboxMessageConflictException>(() =>
                ReceiveCommittedAsync(harness, Received(original.MessageId, changed))
            );

        var otherProducer = new IncomingMessage(
            original.MessageId,
            "returns",
            original.MessageName,
            1,
            original.Payload
        );
        Assert.Equal(
            InboxReceiveResult.Queued,
            await ReceiveCommittedAsync(harness, otherProducer)
        );
        Assert.Equal(
            InboxReceiveResult.Queued,
            await ReceiveCommittedAsync(harness, original, "billing.audit")
        );
        Assert.Equal(4L, await CountAsync(harness, harness.InboxTable));

        static IncomingMessage Received(Guid id, string payload) =>
            new(id, Producer, "orders.placed", 1, Json(payload));
    }

    // Every envelope field takes part, a missing optional one as its own value. Trace context does
    // not: it describes one attempt, and the first delivery's is retained.
    [Fact]
    public async Task Redelivery_ChangedEnvelopeField_ConflictsExceptForTraceContext()
    {
        const string trace = "00-12345678901234567890123456789012-1234567890123456-01";
        await using var harness = await HarnessAsync();
        var original = Envelope(traceParent: trace, traceState: "proof=first");
        var bare = Envelope(tenant: null, correlation: null, causation: null);
        Assert.Equal(InboxReceiveResult.Queued, await ReceiveCommittedAsync(harness, original));
        Assert.Equal(InboxReceiveResult.Queued, await ReceiveCommittedAsync(harness, bare));

        foreach (
            var changed in new[]
            {
                Envelope(original.MessageId, name: "orders.replaced"),
                Envelope(original.MessageId, schema: 2),
                Envelope(original.MessageId, tenant: "tenant-beta"),
                Envelope(original.MessageId, tenant: null),
                Envelope(original.MessageId, correlation: "another"),
                Envelope(original.MessageId, correlation: null),
                Envelope(original.MessageId, causation: "another"),
                Envelope(original.MessageId, causation: null),
                Envelope(bare.MessageId, correlation: null, causation: null),
                Envelope(bare.MessageId, tenant: null, causation: null),
                Envelope(bare.MessageId, tenant: null, correlation: null),
            }
        )
        {
            var conflict = await Assert.ThrowsAsync<InboxMessageConflictException>(() =>
                ReceiveCommittedAsync(harness, changed)
            );
            Assert.Equal(changed.MessageId, conflict.MessageId);
        }

        foreach (
            var repeated in new[]
            {
                Envelope(original.MessageId, traceParent: null),
                Envelope(original.MessageId, traceParent: trace.Replace('1', '2')),
                Envelope(bare.MessageId, tenant: null, correlation: null, causation: null),
            }
        )
            Assert.Equal(
                InboxReceiveResult.AlreadyReceived,
                await ReceiveCommittedAsync(harness, repeated)
            );

        var handler = new RecordingHandler<TStore>();
        for (int index = 0; index < 2; index++)
            Assert.Equal(
                new InboxProcessingResult(1, 0),
                await StepAsync(harness, harness.Processor(), handler)
            );
        var retained = Assert.Single(handler.Handled, message =>
            message.MessageId == original.MessageId
        );
        Assert.Equal(
            ("orders.placed", 1, "tenant-alpha", "conversation", "cause", trace, "proof=first"),
            (
                retained.MessageName,
                retained.SchemaVersion,
                retained.TenantKey,
                retained.CorrelationId,
                retained.CausationId,
                retained.TraceParent,
                retained.TraceState
            )
        );

        static IncomingMessage Envelope(
            Guid? id = null,
            string name = "orders.placed",
            int schema = 1,
            string? tenant = "tenant-alpha",
            string? correlation = "conversation",
            string? causation = "cause",
            string? traceParent = null,
            string? traceState = null
        ) =>
            new(
                id ?? Guid.NewGuid(),
                Producer,
                name,
                schema,
                Amount(),
                tenant,
                correlation,
                causation,
                traceParent,
                traceState
            );
    }

    // A message ID is unique within one subscription and one producer, whose keys compare exactly.
    [Fact]
    public async Task Intake_SameMessageIdInAnotherLane_QueuesAnotherDelivery()
    {
        await using var harness = await HarnessAsync();
        var message = Incoming();
        await ReceiveCommittedAsync(harness, message);
        foreach (
            var (subscription, producer) in new[]
            {
                (Subscription, "returns"),
                (Subscription, Producer.ToUpperInvariant()),
                ("billing.audit", Producer),
                (Subscription.ToUpperInvariant(), Producer),
            }
        )
            Assert.Equal(
                InboxReceiveResult.Queued,
                await ReceiveCommittedAsync(
                    harness,
                    new(message.MessageId, producer, "orders.placed", 1, Json("8")),
                    subscription
                )
            );

        Assert.Equal(5L, await CountAsync(harness, harness.InboxTable));
        var handler = new RecordingHandler<TStore>();
        Assert.Equal(
            new InboxProcessingResult(1, 0),
            await StepAsync(harness, harness.Processor(), handler, subscription: "billing.audit")
        );
        Assert.Equal(
            new InboxProcessingResult(0, 0),
            await StepAsync(harness, harness.Processor(), handler, subscription: "billing.audit")
        );
        Assert.Equal(Producer, Assert.Single(handler.Handled).ProducerKey);
    }

    // Deduplication lasts while the receipt remains, whatever became of the delivery.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Redelivery_OfAProcessedOrDeadLetteredReceipt_IsADuplicateOnlyForTheSamePayload(
        bool deadLettered
    )
    {
        await using var harness = await HarnessAsync();
        var original = Incoming();
        await ReceiveCommittedAsync(harness, original);
        var handler = new InvoiceHandler<TStore>(harness) { Failing = deadLettered };
        var processor = harness.Processor(new InboxPolicy<TStore>("billing.refused"));
        Assert.Equal(
            deadLettered ? new InboxProcessingResult(0, 1) : new InboxProcessingResult(1, 0),
            await StepAsync(harness, processor, handler)
        );

        Assert.Equal(
            InboxReceiveResult.AlreadyReceived,
            await ReceiveCommittedAsync(harness, original)
        );
        await Assert.ThrowsAsync<InboxMessageConflictException>(() =>
            ReceiveCommittedAsync(
                harness,
                new(original.MessageId, Producer, "orders.placed", 1, Json("8"), "tenant-alpha")
            )
        );

        // Neither redelivery revives it.
        Assert.Equal(new InboxProcessingResult(0, 0), await StepAsync(harness, processor, handler));
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.InboxTable,
                deadLettered ? "dead_lettered_at IS NOT NULL" : "processed_at IS NOT NULL"
            )
        );
    }
}
