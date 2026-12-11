using System.Text.Json;
using System.Text.Json.Serialization;

namespace Gloaming.Messaging.Tests;

public sealed class MessageTests
{
    [Theory]
    [InlineData(64)]
    [InlineData(65)]
    public void PayloadDepthMatchesDurableReadersEvenWithLargerProducerLimits(int depth)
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

    // The canonical size arithmetic is owned by the Gloaming.Json suite; this checks that every
    // envelope construction path applies the 1 MiB budget: brackets and quotes plus padding.
    [Theory]
    [InlineData(1_048_572, true)]
    [InlineData(1_048_573, false)]
    public void PayloadBudgetAppliesToEveryEnvelopeConstruction(int padding, bool admitted)
    {
        using var document = JsonDocument.Parse($"[\"{new string('x', padding)}\"]");
        var element = document.RootElement;
        Action[] constructions =
        [
            () => _ = new IncomingMessage(Guid.NewGuid(), "p", "m", 1, element),
            () => _ = new OutgoingMessage(Guid.NewGuid(), "r", "m", 1, element),
            () => _ = OutgoingMessage.FromPayload(Guid.NewGuid(), "r", "m", 1, element, new()),
        ];

        foreach (var construct in constructions)
        {
            if (admitted)
                construct();
            else
                Assert.ThrowsAny<JsonException>(construct);
        }
    }

    // JSONB keeps only the last of repeated object keys, so an envelope that stores or publishes
    // its payload would silently lose the earlier values.
    [Theory]
    [InlineData("""{"x":1,"x":2}""")]
    [InlineData("""{"outer":[{"x":1,"x":2}]}""")]
    [InlineData("""{"x":1,"\u0078":2}""")]
    public void RepeatedPropertyNamesFailEveryEnvelopeConstruction(string json)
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
            Assert.Equal(
                "The message payload repeats a property name within one object, and PostgreSQL JSONB keeps only the last one.",
                Assert.Throws<JsonException>(construct).Message
            );
    }

    [Fact]
    public void TypedExtensionDataThatRepeatsADeclaredPropertyFailsConstruction()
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
    public void IncomingPayloadOutlivesTransportDocumentAndRetainsIndependentIdentityMetadata()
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
    public void IncomingEnvelopeAndOptionalCorrelationMetadataRejectInvalidValues()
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
    public void TypedConstructionUsesConsumerJsonPolicyAndCapturesThePayloadBeforeLaterChanges()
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
    public void TypedConstructionRequiresExplicitJsonPolicyAndANonNullSerializedPayload()
    {
        Assert.Throws<ArgumentNullException>(() =>
            OutgoingMessage.FromPayload(Guid.NewGuid(), "d", "m", 1, new WireItem("x"), null!)
        );
        Assert.Throws<ArgumentException>(() =>
            OutgoingMessage.FromPayload<WireItem?>(Guid.NewGuid(), "d", "m", 1, null, new())
        );
    }

    [Fact]
    public void RetainedPayloadOutlivesItsSourceAndPreservesConsumerMetadata()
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
    public void UndefinedOrNullPayloadCannotBecomeDurableWork()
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
    public void InvalidIdentityOrSchemaFailsAtTheEnvelopeBoundary()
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
    public void DiagnosticMetadataIsExplicitOptionalAndIndependentOfBusinessValidation()
    {
        using var ambient = new System.Diagnostics.Activity("ambient").Start();
        var omitted = OutgoingMessage.FromPayload(
            Guid.NewGuid(),
            "r",
            "m",
            1,
            new { value = 1 },
            new()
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

    private sealed record WireItem(string DisplayName);

    private sealed class ExtendedItem
    {
        public int Quantity { get; init; }

        [JsonExtensionData]
        public Dictionary<string, JsonElement> Extra { get; init; } = [];
    }
}
