using System.Text.Json;
using Gloaming.Json;

namespace Gloaming.Messaging.StorageBehaviour;

// One identity rule on every database: a key means the same lane wherever it is stored, and a
// redelivery is compared as the same JSON value wherever it is retained.
public abstract partial class StorageBehaviour<TStore>
{
    // Keys and codes outside the shared rule (MessagingStorageRules.AdmitKey and
    // MessagingFailureRules.AdmitCode), by name, so the theory data stays well-formed text.
    private static readonly Dictionary<string, (string Key, string Code)> RefusedText = new()
    {
        ["trailing space"] = ("orders ", "billing.failed "),
        ["NUL"] = ("ord\0ers", "billing\0failed"),
        ["unpaired surrogate"] = ("ord\ud800ers", "billing\udc00failed"),
        ["too long"] = (new string('k', 257), new string('c', 129)),
        ["blank"] = ("  ", "  "),
    };

    // Every store refuses such a key or code with the parameter's name before any SQL, so the
    // caller's transaction stays usable: on PostgreSQL a failed statement would abort it.
    [Theory]
    [InlineData("trailing space")]
    [InlineData("NUL")]
    [InlineData("unpaired surrogate")]
    [InlineData("too long")]
    [InlineData("blank")]
    public async Task KeyOrFailureCode_OutsideTheSharedRule_IsRejectedAndLeavesTheTransactionUsable(
        string refused
    )
    {
        await using var harness = await HarnessAsync();
        var (key, code) = RefusedText[refused];
        var processor = harness.Processor();
        var handler = new RecordingHandler<TStore>();
        DateTimeOffset cutoff = await harness.DatabaseNowAsync();

        await using (var transaction = await harness.BeginAsync())
        {
            var tx = transaction.Transaction;
            await Refused("routeKey", () => harness.PendingAsync(tx, key));
            await Refused("routeKey", () => harness.DeleteCompletedAsync(tx, key, cutoff));
            await Refused("routeKey", () =>
                harness.OutboxDeadLetters.ListAsync(tx, key, new(), Token)
            );
            await Refused("routeKey", () =>
                harness.OutboxDeadLetters.GetAsync(tx, key, Guid.NewGuid(), Token)
            );
            await Refused("routeKey", () =>
                harness.OutboxDeadLetters.RetryAsync(tx, key, Guid.NewGuid(), 1, Token)
            );
            await Refused("subscriptionKey", () =>
                harness.Inbox.ReceiveAsync(tx, key, Incoming(), Token)
            );
            await Refused("subscriptionKey", () =>
                processor.ProcessNextAsync(tx, key, handler, Token)
            );
            await Refused("subscriptionKey", () =>
                harness.DeleteProcessedAsync(tx, key, Producer, cutoff)
            );
            await Refused("producerKey", () =>
                harness.DeleteProcessedAsync(tx, Subscription, key, cutoff)
            );
            await Refused("subscriptionKey", () =>
                harness.InboxDeadLetters.ListAsync(tx, key, Producer, new(), Token)
            );
            await Refused("producerKey", () =>
                harness.InboxDeadLetters.GetAsync(tx, Subscription, key, Guid.NewGuid(), Token)
            );
            await Refused("producerKey", () =>
                harness.InboxDeadLetters.RetryAsync(
                    tx,
                    Subscription,
                    key,
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    1,
                    Token
                )
            );
            await Refused("failureCode", () =>
                harness.OutboxDeadLetters.ListAsync(tx, Route, new(FailureCode: code), Token)
            );
            await Refused("failureCode", () =>
                harness.InboxDeadLetters.ListAsync(
                    tx,
                    Subscription,
                    Producer,
                    new(FailureCode: code),
                    Token
                )
            );

            await harness.Outbox.EnqueueAsync(tx, Message(), Token);
            await transaction.CommitAsync();
        }

        Assert.Equal(1L, await CountAsync(harness, harness.OutboxTable));
        Assert.Equal(0L, await CountAsync(harness, harness.InboxTable));
        Assert.Empty(handler.Handled);

        // The envelopes apply the same rule to their own keys.
        Assert.Equal(
            "routeKey",
            Assert
                .ThrowsAny<ArgumentException>(() =>
                    new OutgoingMessage(Guid.NewGuid(), key, Route, 1, Amount())
                )
                .ParamName
        );
        Assert.Equal(
            "producerKey",
            Assert
                .ThrowsAny<ArgumentException>(() =>
                    new IncomingMessage(Guid.NewGuid(), key, "orders.placed", 1, Amount())
                )
                .ParamName
        );

        static async Task Refused(string parameter, Func<Task> operation) =>
            Assert.Equal(
                parameter,
                (await Assert.ThrowsAnyAsync<ArgumentException>(operation)).ParamName
            );
    }

    // Keys of the full 256 code units the rule admits work in every statement of every store.
    [Fact]
    public async Task Key_AtTheLengthLimit_IsAcceptedFromEnqueueAndIntakeThroughRetention()
    {
        await using var harness = await HarnessAsync();
        string route = new('r', TextAdmission.MaximumLength);
        string subscription = new('s', TextAdmission.MaximumLength);
        string producer = new('p', TextAdmission.MaximumLength);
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
            OutboxDispatchResult.Published,
            await harness
                .Dispatcher(publisher)
                .DispatchNextAsync(await harness.DispatchConnectionAsync(), Token)
        );
        Assert.Equal(route, Assert.Single(publisher.Messages).RouteKey);

        var handler = new RecordingHandler<TStore>();
        await using (var transaction = await harness.BeginAsync())
        {
            Assert.Equal(
                InboxProcessingResult.Processed,
                await harness
                    .Processor()
                    .ProcessNextAsync(transaction.Transaction, subscription, handler, Token)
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
                InboxProcessingResult.Processed,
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
            InboxProcessingResult.Processed,
            await StepAsync(harness, harness.Processor(), handler, subscription: "billing.audit")
        );
        Assert.Equal(
            InboxProcessingResult.NoWork,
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
            deadLettered ? InboxProcessingResult.FailureRecorded : InboxProcessingResult.Processed,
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
        Assert.Equal(InboxProcessingResult.NoWork, await StepAsync(harness, processor, handler));
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.InboxTable,
                deadLettered ? "dead_lettered_at IS NOT NULL" : "processed_at IS NOT NULL"
            )
        );
    }

    // The caller's transaction is explicit: beside an ambient one, no operation runs.
    [Fact]
    public async Task StorageOperations_BesideAnAmbientTransaction_AreRejected()
    {
        await using var harness = await HarnessAsync();
        var connection = await harness.DispatchConnectionAsync();
        var cutoff = (await harness.DatabaseNowAsync()).AddMinutes(-1);
        await using var owned = await harness.BeginAsync();
        var tx = owned.Transaction;
        var id = Guid.NewGuid();
        var outbox = harness.OutboxDeadLetters;
        var inbox = harness.InboxDeadLetters;
        var handler = new RecordingHandler<TStore>();
        using (
            var ambient = new System.Transactions.TransactionScope(
                System.Transactions.TransactionScopeAsyncFlowOption.Enabled
            )
        )
            foreach (
                var operation in new Func<Task>[]
                {
                    () => harness.Outbox.EnqueueAsync(tx, Message(), Token),
                    () =>
                        harness
                            .Dispatcher(new RecordingPublisher())
                            .DispatchNextAsync(connection, Token),
                    () => harness.BacklogAsync(tx, Route),
                    () => harness.DeleteCompletedAsync(tx, Route, cutoff),
                    () => outbox.ListAsync(tx, Route, new(), Token),
                    () => outbox.GetAsync(tx, Route, id, Token),
                    () => outbox.RetryAsync(tx, Route, id, 1, Token),
                    () => harness.Inbox.ReceiveAsync(tx, Subscription, Incoming(), Token),
                    () => harness.Processor().ProcessNextAsync(tx, Subscription, handler, Token),
                    () => harness.DeleteProcessedAsync(tx, Subscription, Producer, cutoff),
                    () => inbox.ListAsync(tx, Subscription, Producer, new(), Token),
                    () => inbox.GetAsync(tx, Subscription, Producer, id, Token),
                    () => inbox.RetryAsync(tx, Subscription, Producer, id, id, 1, Token),
                }
            )
                await Assert.ThrowsAsync<InvalidOperationException>(operation);

        await owned.CommitAsync();
        Assert.Equal(0L, await CountAsync(harness, harness.OutboxTable));
        Assert.Equal(0L, await CountAsync(harness, harness.InboxTable));
    }

    // Every store keeps the payload's value, not its insignificant whitespace, and never a longer
    // spelling of its strings than the text it measured: a padded payload is retained in a few
    // bytes, and characters such as emoji and CJK text are kept as written, not escaped.
    [Fact]
    public async Task StoredPayload_WithPaddingAndNonAsciiText_DropsThePaddingAndKeepsTheTextUnescaped()
    {
        await using var harness = await HarnessAsync();
        string padding = new(' ', 100_000);
        JsonElement padded = Json(
            "{" + padding + "\"amount\"" + padding + ":" + padding + "7" + padding + "}"
        );
        string text = string.Concat(Enumerable.Repeat("請求書😀<&'>", 1_000));
        JsonElement unescaped = Json("{\"text\":\"" + text + "\"}");
        Assert.Equal(text.Length + 11, unescaped.GetRawText().Length);

        var paddedIn = new IncomingMessage(Guid.NewGuid(), Producer, "orders.placed", 1, padded);
        await using (var transaction = await harness.BeginAsync())
        {
            await harness.Outbox.EnqueueAsync(
                transaction.Transaction,
                new OutgoingMessage(Guid.NewGuid(), Route, Route, 1, padded),
                Token
            );
            await harness.Outbox.EnqueueAsync(
                transaction.Transaction,
                new OutgoingMessage(Guid.NewGuid(), "billing.text", Route, 1, unescaped),
                Token
            );
            await harness.Inbox.ReceiveAsync(
                transaction.Transaction,
                Subscription,
                paddedIn,
                Token
            );
            await harness.Inbox.ReceiveAsync(
                transaction.Transaction,
                Subscription,
                new IncomingMessage(Guid.NewGuid(), Producer, "orders.placed", 1, unescaped),
                Token
            );
            await transaction.CommitAsync();
        }

        foreach (string table in new[] { harness.OutboxTable, harness.InboxTable })
        {
            string[] stored = await StoredPayloadsAsync(harness, table);
            Assert.Equal(2, stored.Length);
            // PostgreSQL renders a space after each ':' and ','; nothing else is kept.
            string small = Assert.Single(stored, payload => payload.Length < 64);
            Assert.True(JsonElement.DeepEquals(padded, Json(small)), small);
            string large = Assert.Single(stored, payload => payload.Length >= 64);
            Assert.Equal(unescaped.GetRawText(), JsonText.Compact(large));
        }

        // The retained value still identifies the padded redelivery as the same delivery.
        Assert.Equal(
            InboxReceiveResult.AlreadyReceived,
            await ReceiveCommittedAsync(harness, paddedIn)
        );
    }

    // Only the harness's quoted table name is concatenated.
    private static async Task<string[]> StoredPayloadsAsync(
        StorageHarness<TStore> harness,
        string table
    )
    {
        await using var command = harness.Reads.CreateCommand();
        command.CommandText = "SELECT payload FROM " + table;
        await using var reader = await command.ExecuteReaderAsync(Token);
        var payloads = new List<string>();
        while (await reader.ReadAsync(Token))
            payloads.Add(reader.GetString(0));

        return [.. payloads];
    }
}
