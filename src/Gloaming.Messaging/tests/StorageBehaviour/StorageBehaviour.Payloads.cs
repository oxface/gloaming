using System.Text.Json;
using Gloaming.Json;

namespace Gloaming.Messaging.StorageBehaviour;

// Payloads: the envelopes admit any JSON value except null, so every store keeps a number, a
// string, a boolean, an object and an array through enqueue, dispatch, intake and processing.
public abstract partial class StorageBehaviour<TStore>
{
    [Theory]
    [InlineData("7")]
    [InlineData("\"text\"")]
    [InlineData("true")]
    [InlineData("""{"amount":7}""")]
    [InlineData("[7]")]
    public async Task EveryAdmittedJsonValueIsEnqueuedAndDispatched(string json)
    {
        await using var harness = await HarnessAsync();
        JsonElement payload = Json(json);

        var outgoing = new OutgoingMessage(Guid.NewGuid(), Route, Route, 1, payload);
        await using (var transaction = await harness.BeginAsync())
        {
            await harness.Outbox.EnqueueAsync(transaction.Transaction, outgoing, Token);
            await transaction.CommitAsync();
        }

        var publisher = new RecordingPublisher();
        Assert.Equal(
            OutboxDispatchResult.Published,
            await harness
                .Dispatcher(publisher)
                .DispatchNextAsync(await harness.DispatchConnectionAsync(), Token)
        );
        var published = Assert.Single(publisher.Messages);
        Assert.Equal(outgoing.MessageId, published.MessageId);
        Assert.True(
            JsonElement.DeepEquals(payload, published.Payload),
            published.Payload.GetRawText()
        );
    }

    // A redelivery of the same value is already received; a different value of the same kind
    // conflicts and leaves the retained envelope to be processed.
    [Theory]
    [InlineData("7", "8")]
    [InlineData("\"text\"", "\"other\"")]
    [InlineData("true", "false")]
    [InlineData("""{"amount":7}""", """{"amount":8}""")]
    [InlineData("[7]", "[8]")]
    public async Task EveryAdmittedJsonValueIsReceivedComparedAndProcessed(
        string json,
        string differentJson
    )
    {
        await using var harness = await HarnessAsync();
        JsonElement payload = Json(json);

        var incoming = new IncomingMessage(Guid.NewGuid(), Producer, "orders.placed", 1, payload);
        var changed = new IncomingMessage(
            incoming.MessageId,
            Producer,
            incoming.MessageName,
            incoming.SchemaVersion,
            Json(differentJson)
        );
        Assert.Equal(InboxReceiveResult.Queued, await ReceiveAsync(incoming));
        Assert.Equal(InboxReceiveResult.AlreadyReceived, await ReceiveAsync(incoming));
        await using (var transaction = await harness.BeginAsync())
        {
            var conflict = await Assert.ThrowsAsync<InboxMessageConflictException>(() =>
                harness.Inbox.ReceiveAsync(transaction.Transaction, Subscription, changed, Token)
            );
            Assert.Equal(incoming.MessageId, conflict.MessageId);
            await transaction.CommitAsync();
        }

        // A storage-only handler: the harness's business handler reads its own payload shape.
        var handler = new RecordingHandler();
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

        var handled = Assert.Single(handler.Handled);
        Assert.Equal(incoming.MessageId, handled.MessageId);
        Assert.True(JsonElement.DeepEquals(payload, handled.Payload), handled.Payload.GetRawText());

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

    // Each store bounds a payload by the UTF-8 bytes of its JSON text as given, so the measure is
    // the same on every database: whitespace and escapes count as written. A payload of exactly
    // the budget is written; one more byte is refused before any SQL, so the caller's
    // transaction stays usable and commits only the admitted rows.
    [Theory]
    [InlineData(null)]
    [InlineData(64)]
    public async Task EachStoreWritesAPayloadAtItsBudgetAndRefusesOneMoreByte(int? configured)
    {
        await using var harness = await HarnessAsync();
        int budget = configured ?? JsonAdmission.DefaultMaximumBytes;
        var outbox = configured is { } outboxBudget
            ? harness.BudgetedOutbox(outboxBudget)
            : harness.Outbox;
        var inbox = configured is { } inboxBudget
            ? harness.BudgetedInbox(inboxBudget)
            : harness.Inbox;

        await using (var transaction = await harness.BeginAsync())
        {
            await outbox.EnqueueAsync(transaction.Transaction, Outgoing(budget), Token);
            Assert.Equal(
                $"The message payload exceeds {budget} bytes of JSON text.",
                (
                    await Assert.ThrowsAsync<JsonException>(() =>
                        outbox.EnqueueAsync(transaction.Transaction, Outgoing(budget + 1), Token)
                    )
                ).Message
            );
            Assert.Equal(
                InboxReceiveResult.Queued,
                await inbox.ReceiveAsync(transaction.Transaction, Subscription, In(budget), Token)
            );
            await Assert.ThrowsAsync<JsonException>(() =>
                inbox.ReceiveAsync(transaction.Transaction, Subscription, In(budget + 1), Token)
            );
            await transaction.CommitAsync();
        }

        Assert.Equal(1, await CountAsync(harness, harness.OutboxTable));
        Assert.Equal(1, await CountAsync(harness, harness.InboxTable));
        var publisher = new RecordingPublisher();
        Assert.Equal(
            OutboxDispatchResult.Published,
            await harness
                .Dispatcher(publisher)
                .DispatchNextAsync(await harness.DispatchConnectionAsync(), Token)
        );
        Assert.True(
            JsonElement.DeepEquals(Sized(budget), Assert.Single(publisher.Messages).Payload)
        );

        static OutgoingMessage Outgoing(int bytes) =>
            new(Guid.NewGuid(), Route, Route, 1, Sized(bytes));

        static IncomingMessage In(int bytes) =>
            new(Guid.NewGuid(), Producer, "orders.placed", 1, Sized(bytes));
    }

    [Fact]
    public async Task AStoreBudgetMustBePositive()
    {
        await using var harness = await HarnessAsync();

        Assert.Throws<ArgumentOutOfRangeException>(() => harness.BudgetedOutbox(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => harness.BudgetedInbox(0));
    }

    // A store measures a payload as written, and PostgreSQL renders every number positionally.
    // So admission refuses a number whose positional form is more than 32 characters longer
    // than written (1e131000: 8 bytes that render 131,001 digits) before any store sees it, and
    // every store keeps a number at that bound through both directions.
    [Fact]
    public async Task ExponentHeavyNumbersAreRefusedAtAdmissionAndNumbersAtTheBoundAreKept()
    {
        await using var harness = await HarnessAsync();
        const string expansion =
            "The message payload contains a number whose positional form, as PostgreSQL renders it, is more than 32 characters longer than its JSON text.";
        foreach (string heavy in new[] { "[1e131000]", """{"amount":1e36}""", "[-1e-36]" })
        {
            Assert.Equal(
                expansion,
                Assert
                    .Throws<JsonException>(() =>
                        new OutgoingMessage(Guid.NewGuid(), Route, Route, 1, Json(heavy))
                    )
                    .Message
            );
            Assert.Equal(
                expansion,
                Assert
                    .Throws<JsonException>(() =>
                        new IncomingMessage(
                            Guid.NewGuid(),
                            Producer,
                            "orders.placed",
                            1,
                            Json(heavy)
                        )
                    )
                    .Message
            );
        }

        JsonElement bound = Json("""{"amount":1e35,"rate":-1e-35}""");
        var outgoing = new OutgoingMessage(Guid.NewGuid(), Route, Route, 1, bound);
        var incoming = new IncomingMessage(Guid.NewGuid(), Producer, "orders.placed", 1, bound);
        await using (var transaction = await harness.BeginAsync())
        {
            await harness.Outbox.EnqueueAsync(transaction.Transaction, outgoing, Token);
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

        var publisher = new RecordingPublisher();
        Assert.Equal(
            OutboxDispatchResult.Published,
            await harness
                .Dispatcher(publisher)
                .DispatchNextAsync(await harness.DispatchConnectionAsync(), Token)
        );
        var published = Assert.Single(publisher.Messages).Payload;
        Assert.True(JsonElement.DeepEquals(bound, published), published.GetRawText());

        var handler = new RecordingHandler();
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

        var handled = Assert.Single(handler.Handled).Payload;
        Assert.True(JsonElement.DeepEquals(bound, handled), handled.GetRawText());
    }

    // A JSON value of exactly the given UTF-8 length, with whitespace and an escape.
    private static JsonElement Sized(int bytes)
    {
        const string Prefix = "[ \"\\u00e9\", \"";
        return Json(Prefix + new string('x', bytes - Prefix.Length - 2) + "\"]");
    }

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private sealed class RecordingHandler : IInboxHandler<TStore>
    {
        public List<IncomingMessage> Handled { get; } = [];

        public Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken)
        {
            Handled.Add(delivery.Message);
            return Task.CompletedTask;
        }
    }
}
