using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Gloaming.Json;
using Gloaming.Messaging.StorageAuthoring;

namespace Gloaming.Messaging.Tests;

public sealed class MessageTests
{
    [Theory]
    [InlineData(64)]
    [InlineData(65)]
    public void PayloadDepth_AtTheLimitOrOneOver_IsAdmittedOnlyAtTheLimit(int depth)
    {
        string json = new string('[', depth) + "1" + new string(']', depth);
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 128 });
        var options = new JsonSerializerOptions { MaxDepth = 128 };

        if (depth > 64)
        {
            Assert.ThrowsAny<JsonException>(() =>
                new IncomingMessage(Guid.NewGuid(), "producer", "deep", 1, document.RootElement)
            );
            Assert.ThrowsAny<JsonException>(() =>
                new OutgoingMessage(Guid.NewGuid(), "route", "deep", 1, document.RootElement)
            );
            Assert.ThrowsAny<JsonException>(() =>
                OutgoingMessage.FromPayload(
                    Guid.NewGuid(),
                    "route",
                    "deep",
                    1,
                    document.RootElement,
                    options
                )
            );
            return;
        }

        var incoming = new IncomingMessage(
            Guid.NewGuid(),
            "producer",
            "deep",
            1,
            document.RootElement
        );
        var outgoing = OutgoingMessage.FromPayload(
            Guid.NewGuid(),
            "route",
            "deep",
            1,
            document.RootElement,
            options
        );
        document.Dispose();

        Assert.Equal(json, incoming.Payload.GetRawText());
        Assert.Equal(json, outgoing.Payload.GetRawText());
    }

    // The store that writes an envelope applies its size budget; construction applies none, so a
    // store configured above the default can accept the envelope.
    [Fact]
    public void Payload_OverTheDefaultBudget_IsAdmittedByEveryEnvelopeConstruction()
    {
        using var document = JsonDocument.Parse(
            $"[\"{new string('x', JsonAdmission.DefaultMaxBytes)}\"]"
        );
        var element = document.RootElement;

        _ = new IncomingMessage(Guid.NewGuid(), "p", "m", 1, element);
        _ = new OutgoingMessage(Guid.NewGuid(), "r", "m", 1, element);
        _ = OutgoingMessage.FromPayload(Guid.NewGuid(), "r", "m", 1, element, new());
    }

    // JSONB keeps only the last of repeated object keys, so an envelope that stores or publishes
    // its payload would silently lose the earlier values.
    [Theory]
    [InlineData("""{"x":1,"x":2}""")]
    [InlineData("""{"outer":[{"x":1,"x":2}]}""")]
    [InlineData("""{"x":1,"\u0078":2}""")]
    public void RepeatedPropertyName_InAPayload_IsRejectedByEveryEnvelopeConstruction(string json)
    {
        using var document = JsonDocument.Parse(json);
        var element = document.RootElement;
        Action[] constructions =
        [
            () => _ = new IncomingMessage(Guid.NewGuid(), "p", "m", 1, element),
            () => _ = new OutgoingMessage(Guid.NewGuid(), "r", "m", 1, element),
            () => _ = OutgoingMessage.FromPayload(Guid.NewGuid(), "r", "m", 1, element, new()),
        ];

        foreach (var construct in constructions)
            Assert.Throws<JsonException>(construct);
    }

    // PostgreSQL renders every number positionally: 1e131000, 8 bytes as written, has 131,001 digits.
    // So the positional form may be at most 320 characters longer than the number as written.
    [Theory]
    [InlineData("[1e131000]")]
    [InlineData("""{"amount":1e325}""")]
    [InlineData("[-1e-325]")]
    public void Number_ExpandingBeyondTheBound_IsRejectedByEveryEnvelopeConstruction(string json)
    {
        var payload = JsonElement.Parse(json);
        Action[] constructions =
        [
            () => _ = new IncomingMessage(Guid.NewGuid(), "p", "m", 1, payload),
            () => _ = new OutgoingMessage(Guid.NewGuid(), "r", "m", 1, payload),
            () => _ = OutgoingMessage.FromPayload(Guid.NewGuid(), "r", "m", 1, payload, new()),
        ];

        foreach (var construct in constructions)
            Assert.Throws<JsonException>(construct);
    }

    [Fact]
    public void ExtensionData_RepeatingADeclaredProperty_IsRejected()
    {
        var repeated = new ExtendedItem
        {
            Quantity = 1,
            Extra = new() { ["Quantity"] = JsonSerializer.SerializeToElement(2) },
        };
        var distinct = new ExtendedItem
        {
            Quantity = 1,
            Extra = new() { ["Note"] = JsonSerializer.SerializeToElement("kept") },
        };

        Assert.Throws<JsonException>(() =>
            OutgoingMessage.FromPayload(Guid.NewGuid(), "r", "m", 1, repeated, new())
        );
        Assert.Equal(
            """{"Quantity":1,"Note":"kept"}""",
            OutgoingMessage
                .FromPayload(Guid.NewGuid(), "r", "m", 1, distinct, new())
                .Payload.GetRawText()
        );
    }

    [Fact]
    public void IncomingEnvelope_AfterTheTransportDocumentIsDisposed_KeepsPayloadAndMetadataForAReply()
    {
        IncomingMessage incoming;
        Guid id = Guid.NewGuid();
        using (var document = JsonDocument.Parse("{\"quantity\":3}"))
            incoming = new(
                id,
                "inventory",
                "issued",
                1,
                document.RootElement,
                "alpha",
                "conversation",
                "cause"
            );
        Assert.Equal(id, incoming.MessageId);
        Assert.Equal("inventory", incoming.ProducerKey);
        Assert.Equal("alpha", incoming.TenantKey);
        Assert.Equal("conversation", incoming.CorrelationId);
        Assert.Equal("cause", incoming.CausationId);
        Assert.Equal(3, incoming.Payload.GetProperty("quantity").GetInt32());
        var outgoing = OutgoingMessage.FromPayload(
            Guid.NewGuid(),
            "reply",
            "handled",
            1,
            new WireItem("ok"),
            new JsonSerializerOptions(),
            incoming.TenantKey,
            incoming.CorrelationId,
            incoming.MessageId.ToString()
        );
        Assert.Equal("conversation", outgoing.CorrelationId);
        Assert.Equal(id.ToString(), outgoing.CausationId);
    }

    [Fact]
    public void IncomingEnvelopeAndOutgoingCausationId_WithAnInvalidValue_AreRejected()
    {
        var payload = JsonSerializer.SerializeToElement(new { value = 1 });
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new IncomingMessage(Guid.Empty, "p", "m", 1, payload)
        );
        Assert.Throws<ArgumentException>(() =>
            new IncomingMessage(Guid.NewGuid(), " ", "m", 1, payload)
        );
        Assert.Throws<ArgumentException>(() =>
            new IncomingMessage(Guid.NewGuid(), "p", "m", 1, default)
        );
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new IncomingMessage(Guid.NewGuid(), "p", "m", 0, payload)
        );
        Assert.Throws<ArgumentException>(() =>
            new IncomingMessage(Guid.NewGuid(), "p", "m", 1, payload, correlationId: " ")
        );
        Assert.Throws<ArgumentException>(() =>
            new OutgoingMessage(Guid.NewGuid(), "r", "m", 1, payload, causationId: " ")
        );
    }

    [Fact]
    public void TypedPayload_ChangedAfterConstruction_KeepsTheValueSerializedWithTheCallersOptions()
    {
        var payload = new List<WireItem> { new("first") };
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        Guid id = Guid.NewGuid();
        var message = OutgoingMessage.FromPayload(
            id,
            "commands.export",
            "exports.render",
            2,
            payload,
            options,
            "Tenant A"
        );
        payload.Add(new("later"));

        Assert.Equal(id, message.MessageId);
        Assert.Equal("commands.export", message.RouteKey);
        Assert.Equal("exports.render", message.MessageName);
        Assert.Equal("Tenant A", message.TenantKey);
        var item = Assert.Single(message.Payload.EnumerateArray());
        Assert.Equal("first", item.GetProperty("displayName").GetString());
        Assert.False(item.TryGetProperty("DisplayName", out _));
    }

    [Fact]
    public void TypedConstruction_WithoutJsonOptionsOrWithANullPayload_IsRejected()
    {
        Assert.Throws<ArgumentNullException>(() =>
            OutgoingMessage.FromPayload(Guid.NewGuid(), "d", "m", 1, new WireItem("x"), null!)
        );
        Assert.Throws<ArgumentException>(() =>
            OutgoingMessage.FromPayload<WireItem?>(Guid.NewGuid(), "d", "m", 1, null, new())
        );
    }

    [Fact]
    public void OutgoingEnvelope_AfterTheSourceDocumentIsDisposed_KeepsPayloadAndMetadata()
    {
        Guid id = Guid.NewGuid();
        OutgoingMessage message;
        using (var document = JsonDocument.Parse("{\"optional\":null,\"quantity\":2.5}"))
            message = new(
                id,
                "commands.export",
                "exports.render",
                3,
                document.RootElement,
                "Tenant A"
            );
        Assert.Equal(id, message.MessageId);
        Assert.Equal("commands.export", message.RouteKey);
        Assert.Equal("exports.render", message.MessageName);
        Assert.Equal(3, message.SchemaVersion);
        Assert.Equal("Tenant A", message.TenantKey);
        Assert.Equal(2.5m, message.Payload.GetProperty("quantity").GetDecimal());
        Assert.Equal(JsonValueKind.Null, message.Payload.GetProperty("optional").ValueKind);
    }

    [Fact]
    public void OutgoingPayload_UndefinedOrNull_IsRejected()
    {
        Assert.Throws<ArgumentException>(() =>
            new OutgoingMessage(Guid.NewGuid(), "d", "m", 1, default)
        );
        Assert.Throws<ArgumentException>(() =>
            new OutgoingMessage(
                Guid.NewGuid(),
                "d",
                "m",
                1,
                JsonSerializer.SerializeToElement<object?>(null)
            )
        );
    }

    [Fact]
    public void OutgoingEnvelope_WithAnInvalidIdSchemaRouteOrTenant_IsRejected()
    {
        var payload = JsonSerializer.SerializeToElement(new { value = 1 });
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new OutgoingMessage(Guid.Empty, "d", "m", 1, payload)
        );
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new OutgoingMessage(Guid.NewGuid(), "d", "m", 0, payload)
        );
        Assert.Throws<ArgumentException>(() =>
            new OutgoingMessage(Guid.NewGuid(), " ", "m", 1, payload)
        );
        Assert.Throws<ArgumentException>(() =>
            new OutgoingMessage(Guid.NewGuid(), "d", "m", 1, payload, " ")
        );
    }

    [Fact]
    public void TraceContext_OnAnEnvelope_IsKeptOnlyIfTheCallerSuppliesAValidOne()
    {
        using var ambient = new Activity("ambient").Start();
        var omitted = new OutgoingMessage(
            Guid.NewGuid(),
            "r",
            "m",
            1,
            JsonSerializer.SerializeToElement(new { value = 1 })
        );
        Assert.Null(omitted.TraceParent);
        Assert.Null(omitted.TraceState);

        var supplied = OutgoingMessage.FromPayload(
            Guid.NewGuid(),
            "r",
            "m",
            1,
            new { value = 1 },
            new(),
            traceParent: "invalid-parent",
            traceState: "opaque-state"
        );
        Assert.Null(supplied.TraceParent);
        Assert.Null(supplied.TraceState);
        const string parent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";
        var incoming = new IncomingMessage(
            supplied.MessageId,
            "p",
            "m",
            1,
            supplied.Payload,
            traceParent: parent,
            traceState: "opaque-state"
        );
        Assert.Equal(parent, incoming.TraceParent);
        Assert.Equal("opaque-state", incoming.TraceState);
    }

    [Fact]
    public void TraceContext_NotPassedToFromPayload_IsTheCurrentActivitys()
    {
        var before = Activity.Current;
        Activity.Current = null;
        try
        {
            Assert.Null(Create().TraceParent);

            using var current = new Activity("producer") { TraceStateString = "vendor=current" };
            current.SetIdFormat(ActivityIdFormat.W3C).Start();
            var implied = Create();
            Assert.Equal(current.Id, implied.TraceParent);
            Assert.Equal("vendor=current", implied.TraceState);
            Assert.Equal("vendor=current", Create(state: "vendor=orphan").TraceState);

            const string parent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";
            var selected = Create(parent);
            Assert.Equal(parent, selected.TraceParent);
            Assert.Null(selected.TraceState);
        }
        finally
        {
            Activity.Current = before;
        }

        static OutgoingMessage Create(string? parent = null, string? state = null) =>
            OutgoingMessage.FromPayload(
                Guid.NewGuid(),
                "r",
                "m",
                1,
                new { value = 1 },
                new(),
                traceParent: parent,
                traceState: state
            );
    }

    // A log line of a retained record must not hold what the message or the consumer's state holds.
    [Fact]
    public void RetainedRecords_AsText_NameTheirIdentityAndNoCargo()
    {
        const string cargo = "\"cargo\"";
        var id = Guid.NewGuid();
        (object Record, string Identity)[] records =
        [
            (
                new RetainedIncoming(
                    "producer",
                    id,
                    0,
                    0,
                    "name",
                    1,
                    cargo,
                    cargo,
                    cargo,
                    cargo,
                    cargo,
                    cargo
                ),
                id.ToString()
            ),
            (
                new RetainedOutgoing(
                    id,
                    "route",
                    "name",
                    1,
                    cargo,
                    cargo,
                    cargo,
                    cargo,
                    cargo,
                    cargo,
                    0,
                    0
                ),
                id.ToString()
            ),
            (new RetainedContribution("name", 1, cargo), "name"),
            (
                new RetainedContributionSet(
                    cargo,
                    cargo,
                    null,
                    cargo,
                    cargo,
                    ContributionSetState.Completed
                ),
                nameof(ContributionSetState.Completed)
            ),
            (new RetainedRecurringIntent("hourly", cargo, RecurringIntentState.Active), "hourly"),
            (
                new WorkflowSnapshot<string>(
                    new(id, cargo),
                    1,
                    2,
                    WorkflowStatus.Waiting,
                    cargo,
                    null,
                    cargo
                ),
                id.ToString()
            ),
        ];

        Assert.All(records, item =>
        {
            Assert.Contains(item.Identity, item.Record.ToString());
            Assert.DoesNotContain("cargo", item.Record.ToString());
        });
    }

    [Fact]
    public void InboxDelivery_AsText_NamesItsMessageAndNoCargo()
    {
        var id = Guid.NewGuid();
        var delivery = new InboxDelivery(CargoIncoming(id), null!);

        Assert.Equal(
            $"InboxDelivery {{ ProducerKey = producer, MessageId = {id}, MessageName = name, SchemaVersion = 1 }}",
            delivery.ToString()
        );
    }

    [Fact]
    public void InboxFailure_AsText_NamesItsMessageAndNoCargo()
    {
        var id = Guid.NewGuid();
        var failure = new InboxFailure(
            "subscription",
            CargoIncoming(id),
            new InvalidOperationException("cargo"),
            3,
            2
        );

        Assert.Equal(
            $"InboxFailure {{ SubscriptionKey = subscription, ProducerKey = producer, MessageId = {id}, MessageName = name, SchemaVersion = 1, FailureCount = 3 }}",
            failure.ToString()
        );
    }

    [Fact]
    public void OutboxFailure_AsText_NamesItsMessageAndNoCargo()
    {
        var id = Guid.NewGuid();
        var message = new OutgoingMessage(
            id,
            "route",
            "name",
            1,
            JsonElement.Parse("\"cargo\""),
            "cargo-tenant",
            "cargo-correlation",
            "cargo-causation",
            CargoTraceParent,
            "cargo=state"
        );
        var failure = new OutboxFailure(message, new InvalidOperationException("cargo"), 3, 2);

        Assert.Equal(
            $"OutboxFailure {{ MessageId = {id}, RouteKey = route, MessageName = name, SchemaVersion = 1, FailureCount = 3 }}",
            failure.ToString()
        );
    }

    // Valid, so that the envelope keeps it and the trace state beside it.
    private const string CargoTraceParent =
        "00-0123456789abcdef0123456789abcdef-0123456789abcdef-01";

    private static IncomingMessage CargoIncoming(Guid id) =>
        new(
            id,
            "producer",
            "name",
            1,
            JsonElement.Parse("\"cargo\""),
            "cargo-tenant",
            "cargo-correlation",
            "cargo-causation",
            CargoTraceParent,
            "cargo=state"
        );

    private sealed record WireItem(string DisplayName);

    private sealed class ExtendedItem
    {
        public int Quantity { get; init; }

        [JsonExtensionData]
        public Dictionary<string, JsonElement> Extra { get; init; } = [];
    }
}
