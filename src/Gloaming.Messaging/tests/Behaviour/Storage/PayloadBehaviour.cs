using System.Runtime.InteropServices;
using System.Text.Json;
using Gloaming.Json;

namespace Gloaming.Messaging.StorageBehaviour;

// Payloads: the envelopes admit any JSON value except null, so every store keeps a number, a
// string, a boolean, an object and an array through enqueue, dispatch, intake and processing.
public abstract class PayloadBehaviour<TStore> : StorageSuite<TStore>
{
    // A fresh database with the outbox, inbox and invoices tables.
    protected abstract Task<StorageHarness<TStore>> HarnessAsync();

    [Theory]
    [InlineData("7")]
    [InlineData("\"text\"")]
    [InlineData("true")]
    [InlineData("""{"amount":7}""")]
    [InlineData("[7]")]
    public async Task JsonValue_OfEachKindButNull_IsEnqueuedAndDispatchedUnchanged(string json)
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
            new OutboxDispatchResult(1, 0, 0),
            await harness
                .Dispatcher(publisher)
                .DispatchAsync(await harness.DispatchConnectionAsync(), 1, Token)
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
    public async Task JsonValue_OfEachKindButNull_IsProcessedAndConflictsWithAnotherValue(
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
        var handler = new RecordingHandler<TStore>();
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
    // transaction stays usable and commits only the admitted rows. The outbox's check without a
    // write has the same limit and stores nothing. A configured budget reaches the store through
    // its constructor and through its registration.
    [Theory]
    [InlineData(null, false)]
    [InlineData(64, false)]
    [InlineData(64, true)]
    public async Task Payload_AtTheBudgetOrOneByteOver_IsWrittenOnlyAtTheBudget(
        int? configured,
        bool registered
    )
    {
        await using var harness = await HarnessAsync();
        int budget = configured ?? JsonAdmission.DefaultMaxBytes;
        var outbox = configured switch
        {
            null => harness.Outbox,
            int bytes when registered => harness.RegisteredOutbox(bytes),
            int bytes => harness.BudgetedOutbox(bytes),
        };
        var inbox = configured switch
        {
            null => harness.Inbox,
            int bytes when registered => harness.RegisteredInbox(bytes),
            int bytes => harness.BudgetedInbox(bytes),
        };

        await using (var transaction = await harness.BeginAsync())
        {
            await outbox.EnqueueAsync(transaction.Transaction, Outgoing(budget), Token);
            await Assert.ThrowsAsync<JsonException>(() =>
                outbox.EnqueueAsync(transaction.Transaction, Outgoing(budget + 1), Token)
            );
            outbox.Admit(Outgoing(budget));
            Assert.Throws<JsonException>(() => outbox.Admit(Outgoing(budget + 1)));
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
            new OutboxDispatchResult(1, 0, 0),
            await harness
                .Dispatcher(publisher)
                .DispatchAsync(await harness.DispatchConnectionAsync(), 1, Token)
        );
        Assert.True(
            JsonElement.DeepEquals(Sized(budget), Assert.Single(publisher.Messages).Payload)
        );

        static OutgoingMessage Outgoing(int bytes) =>
            new(Guid.NewGuid(), Route, Route, 1, Sized(bytes));

        static IncomingMessage In(int bytes) =>
            new(Guid.NewGuid(), Producer, "orders.placed", 1, Sized(bytes));
    }

    // PostgreSQL renders a stored payload with a space after every ',' and ':', and its outbox
    // dispatcher and inbox processor hand the payload on without that whitespace. So on every
    // database a separator-heavy payload of exactly the budget is published at that length, an
    // inbox with the same budget receives it, and its handler gets text that an outbox with the
    // same budget accepts again.
    [Fact]
    public async Task Payload_AtTheBudget_IsHandedOnWithinTheSameBudget()
    {
        await using var harness = await HarnessAsync();
        int budget = JsonAdmission.DefaultMaxBytes;
        JsonElement payload = SeparatorHeavy(budget);
        Assert.Equal(budget, JsonMarshal.GetRawUtf8Value(payload).Length);

        await using (var transaction = await harness.BeginAsync())
        {
            await harness.Outbox.EnqueueAsync(
                transaction.Transaction,
                new OutgoingMessage(Guid.NewGuid(), Route, Route, 1, payload),
                Token
            );
            await transaction.CommitAsync();
        }

        var publisher = new RecordingPublisher();
        Assert.Equal(
            new OutboxDispatchResult(1, 0, 0),
            await harness
                .Dispatcher(publisher)
                .DispatchAsync(await harness.DispatchConnectionAsync(), 1, Token)
        );
        var published = Assert.Single(publisher.Messages);
        Assert.Equal(budget, JsonMarshal.GetRawUtf8Value(published.Payload).Length);
        Assert.True(JsonElement.DeepEquals(payload, published.Payload));

        var handler = new RecordingHandler<TStore>();
        await using (var transaction = await harness.BeginAsync())
        {
            Assert.Equal(
                InboxReceiveResult.Queued,
                await harness.Inbox.ReceiveAsync(
                    transaction.Transaction,
                    Subscription,
                    new IncomingMessage(
                        published.MessageId,
                        Producer,
                        "orders.placed",
                        1,
                        published.Payload
                    ),
                    Token
                )
            );
            await transaction.CommitAsync();
        }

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

        var handled = Assert.Single(handler.Handled).Payload;
        Assert.Equal(budget, JsonMarshal.GetRawUtf8Value(handled).Length);
        Assert.True(JsonElement.DeepEquals(payload, handled));
        await using (var transaction = await harness.BeginAsync())
        {
            await harness.Outbox.EnqueueAsync(
                transaction.Transaction,
                new OutgoingMessage(Guid.NewGuid(), Route, Route, 1, handled),
                Token
            );
            await transaction.CommitAsync();
        }
    }

    // A store measures a payload as written, and PostgreSQL renders every number positionally. So an
    // envelope refuses a number whose positional form is more than 320 characters longer than written
    // (Messaging.Tests' MessageTests), and every store keeps the extreme doubles, one of which is at
    // that bound, in both directions.
    [Fact]
    public async Task Number_AtTheExpansionBound_IsKeptInBothDirections()
    {
        await using var harness = await HarnessAsync();
        JsonElement bound = JsonSerializer.SerializeToElement(
            new { amount = double.MaxValue, rate = double.Epsilon }
        );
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
            new OutboxDispatchResult(1, 0, 0),
            await harness
                .Dispatcher(publisher)
                .DispatchAsync(await harness.DispatchConnectionAsync(), 1, Token)
        );
        var published = Assert.Single(publisher.Messages).Payload;
        Assert.True(JsonElement.DeepEquals(bound, published), published.GetRawText());

        var handler = new RecordingHandler<TStore>();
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

        var handled = Assert.Single(handler.Handled).Payload;
        Assert.True(JsonElement.DeepEquals(bound, handled), handled.GetRawText());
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

    // A JSON value of exactly the given UTF-8 length: about a quarter of it separators, then a
    // string holding ", " and ": " between two escaped quotes and an escaped backslash.
    private static JsonElement SeparatorHeavy(int bytes)
    {
        const string Prefix = "{\"items\":[";
        const string Middle = "],\"note\":\"a, b: \\\"c d\\\" \\\\ e";
        const string Suffix = "\"}";
        int items = bytes / 4;
        string list = string.Join(',', Enumerable.Repeat("0", items));
        int pad = bytes - Prefix.Length - list.Length - Middle.Length - Suffix.Length;
        return Json(Prefix + list + Middle + new string('x', pad) + Suffix);
    }

    // A JSON value of exactly the given UTF-8 length, with whitespace and an escape.
    private static JsonElement Sized(int bytes)
    {
        const string Prefix = "[ \"\\u00e9\", \"";
        return Json(Prefix + new string('x', bytes - Prefix.Length - 2) + "\"]");
    }
}
