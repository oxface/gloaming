using System.Text.Json;

namespace Gloaming.Messaging.Tests;

// PostgreSQL text cannot store NUL, and providers cannot encode an unpaired surrogate as UTF-8.
// Business metadata is rejected at construction; diagnostic trace context is omitted instead, so
// it never rejects otherwise valid work.
public sealed class EnvelopeTextTests
{
    private const string Parent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";

    private static readonly JsonElement Payload = JsonSerializer.SerializeToElement(new { a = 1 });

    [Theory]
    [InlineData("producerKey")]
    [InlineData("messageName")]
    [InlineData("tenantKey")]
    [InlineData("correlationId")]
    [InlineData("causationId")]
    public void IncomingIdentityTextContainingNulIsRejectedAtConstruction(string field)
    {
        var rejection = Assert.Throws<ArgumentException>(() =>
            new IncomingMessage(
                Guid.NewGuid(),
                field == "producerKey" ? "exp\0orts" : "exports",
                field == "messageName" ? "render\0" : "render",
                1,
                Payload,
                field == "tenantKey" ? "\0alpha" : "alpha",
                field == "correlationId" ? "conver\0sation" : "conversation",
                field == "causationId" ? "cause\0" : "cause"
            )
        );
        Assert.Equal(field, rejection.ParamName);
    }

    [Theory]
    [InlineData("routeKey")]
    [InlineData("messageName")]
    [InlineData("tenantKey")]
    [InlineData("correlationId")]
    [InlineData("causationId")]
    public void OutgoingIdentityTextContainingNulIsRejectedAtConstruction(string field)
    {
        var rejection = Assert.Throws<ArgumentException>(() =>
            OutgoingMessage.FromPayload(
                Guid.NewGuid(),
                field == "routeKey" ? "exp\0orts" : "exports",
                field == "messageName" ? "render\0" : "render",
                1,
                new { a = 1 },
                new JsonSerializerOptions(),
                field == "tenantKey" ? "\0alpha" : "alpha",
                field == "correlationId" ? "conver\0sation" : "conversation",
                field == "causationId" ? "cause\0" : "cause"
            )
        );
        Assert.Equal(field, rejection.ParamName);
    }

    // Npgsql encodes text parameters as strict UTF-8, which has no encoding for a surrogate that
    // is not part of a high-low pair. Cases are named so theory data stays well-formed itself.
    private static readonly Dictionary<string, string> UnpairedSurrogates = new()
    {
        ["lone high"] = "ab\ud800cd",
        ["trailing high"] = "abc\udbff",
        ["lone low"] = "ab\udc00cd",
        ["leading low"] = "\udfffabc",
        ["reversed pair"] = "ab\udc00\ud800cd",
        ["low before low"] = "a\udc00\udc00b",
        ["high before high"] = "a\ud83d\ud83d\ude00b",
    };

    public static TheoryData<string, string> IncomingUnpairedSurrogateText =>
        FieldCases("producerKey", "messageName", "tenantKey", "correlationId", "causationId");

    public static TheoryData<string, string> OutgoingUnpairedSurrogateText =>
        FieldCases("routeKey", "messageName", "tenantKey", "correlationId", "causationId");

    [Theory]
    [MemberData(nameof(IncomingUnpairedSurrogateText))]
    public void IncomingIdentityTextWithAnUnpairedSurrogateIsRejectedAtConstruction(
        string field,
        string surrogate
    )
    {
        string bad = UnpairedSurrogates[surrogate];
        var rejection = Assert.Throws<ArgumentException>(() =>
            new IncomingMessage(
                Guid.NewGuid(),
                field == "producerKey" ? bad : "exports",
                field == "messageName" ? bad : "render",
                1,
                Payload,
                field == "tenantKey" ? bad : "alpha",
                field == "correlationId" ? bad : "conversation",
                field == "causationId" ? bad : "cause"
            )
        );
        Assert.Equal(field, rejection.ParamName);
        Assert.StartsWith("Text cannot contain an unpaired surrogate", rejection.Message);
    }

    [Theory]
    [MemberData(nameof(OutgoingUnpairedSurrogateText))]
    public void OutgoingIdentityTextWithAnUnpairedSurrogateIsRejectedAtConstruction(
        string field,
        string surrogate
    )
    {
        string bad = UnpairedSurrogates[surrogate];
        var rejection = Assert.Throws<ArgumentException>(() =>
            OutgoingMessage.FromPayload(
                Guid.NewGuid(),
                field == "routeKey" ? bad : "exports",
                field == "messageName" ? bad : "render",
                1,
                new { a = 1 },
                new JsonSerializerOptions(),
                field == "tenantKey" ? bad : "alpha",
                field == "correlationId" ? bad : "conversation",
                field == "causationId" ? bad : "cause"
            )
        );
        Assert.Equal(field, rejection.ParamName);
        Assert.StartsWith("Text cannot contain an unpaired surrogate", rejection.Message);
    }

    [Fact]
    public void IdentityTextWithSurrogatePairsIsRetainedUnchanged()
    {
        // U+1F600 and U+10FFFF, including a pair at each end of the value.
        const string paired = "\ud83d\ude00a\udbff\udfffb\ud83d\ude00";
        var incoming = new IncomingMessage(
            Guid.NewGuid(),
            paired,
            paired,
            1,
            Payload,
            paired,
            paired,
            paired
        );
        var outgoing = new OutgoingMessage(
            Guid.NewGuid(),
            paired,
            paired,
            1,
            Payload,
            paired,
            paired,
            paired
        );

        Assert.All(
            new[]
            {
                incoming.ProducerKey,
                incoming.MessageName,
                incoming.TenantKey,
                incoming.CorrelationId,
                incoming.CausationId,
                outgoing.RouteKey,
                outgoing.MessageName,
                outgoing.TenantKey,
                outgoing.CorrelationId,
                outgoing.CausationId,
            },
            value => Assert.Equal(paired, value)
        );
    }

    // Each field is bounded at 256 UTF-16 code units, so a retained row and every span that
    // copies its identity text stay within a fixed size whatever a peer sends.
    public static TheoryData<string> IncomingFields =>
        ["producerKey", "messageName", "tenantKey", "correlationId", "causationId"];

    public static TheoryData<string> OutgoingFields =>
        ["routeKey", "messageName", "tenantKey", "correlationId", "causationId"];

    [Theory]
    [MemberData(nameof(IncomingFields))]
    public void IncomingIdentityTextLongerThan256CodeUnitsIsRejectedAtConstruction(string field)
    {
        var rejection = Assert.Throws<ArgumentException>(() => Incoming(field, Text(257)));
        Assert.Equal(field, rejection.ParamName);
        Assert.StartsWith("Text cannot exceed 256 UTF-16 code units.", rejection.Message);
    }

    [Theory]
    [MemberData(nameof(OutgoingFields))]
    public void OutgoingIdentityTextLongerThan256CodeUnitsIsRejectedAtConstruction(string field)
    {
        var rejection = Assert.Throws<ArgumentException>(() => Outgoing(field, Text(257)));
        Assert.Equal(field, rejection.ParamName);
        Assert.StartsWith("Text cannot exceed 256 UTF-16 code units.", rejection.Message);
    }

    [Theory]
    [MemberData(nameof(IncomingFields))]
    public void IncomingIdentityTextOf256CodeUnitsIsRetainedUnchanged(string field)
    {
        string longest = Text(256);
        var message = Incoming(field, longest);

        Assert.Equal(
            longest,
            field switch
            {
                "producerKey" => message.ProducerKey,
                "messageName" => message.MessageName,
                "tenantKey" => message.TenantKey,
                "correlationId" => message.CorrelationId,
                _ => message.CausationId,
            }
        );
    }

    [Theory]
    [MemberData(nameof(OutgoingFields))]
    public void OutgoingIdentityTextOf256CodeUnitsIsRetainedUnchanged(string field)
    {
        string longest = Text(256);
        var message = Outgoing(field, longest);

        Assert.Equal(
            longest,
            field switch
            {
                "routeKey" => message.RouteKey,
                "messageName" => message.MessageName,
                "tenantKey" => message.TenantKey,
                "correlationId" => message.CorrelationId,
                _ => message.CausationId,
            }
        );
    }

    // The bound counts UTF-16 code units, so a surrogate pair counts as two.
    [Fact]
    public void SurrogatePairsCountAsTwoCodeUnits()
    {
        string pairs = string.Concat(Enumerable.Repeat("\ud83d\ude00", 128));

        Assert.Equal(pairs, Incoming("tenantKey", pairs).TenantKey);
        Assert.Equal(pairs, Outgoing("tenantKey", pairs).TenantKey);
        Assert.Equal(
            "tenantKey",
            Assert.Throws<ArgumentException>(() => Incoming("tenantKey", "a" + pairs)).ParamName
        );
        Assert.Equal(
            "tenantKey",
            Assert.Throws<ArgumentException>(() => Outgoing("tenantKey", "a" + pairs)).ParamName
        );
    }

    private static string Text(int length) => new('k', length);

    private static IncomingMessage Incoming(string field, string value) =>
        new(
            Guid.NewGuid(),
            field == "producerKey" ? value : "exports",
            field == "messageName" ? value : "render",
            1,
            Payload,
            field == "tenantKey" ? value : "alpha",
            field == "correlationId" ? value : "conversation",
            field == "causationId" ? value : "cause"
        );

    private static OutgoingMessage Outgoing(string field, string value) =>
        OutgoingMessage.FromPayload(
            Guid.NewGuid(),
            field == "routeKey" ? value : "exports",
            field == "messageName" ? value : "render",
            1,
            new { a = 1 },
            new JsonSerializerOptions(),
            field == "tenantKey" ? value : "alpha",
            field == "correlationId" ? value : "conversation",
            field == "causationId" ? value : "cause"
        );

    private static TheoryData<string, string> FieldCases(params string[] fields)
    {
        var cases = new TheoryData<string, string>();
        foreach (string field in fields)
        foreach (string surrogate in UnpairedSurrogates.Keys)
            cases.Add(field, surrogate);
        return cases;
    }

    public static TheoryData<string, string?, bool> UnusableTraceContext =>
        new()
        {
            // A parent native diagnostics cannot parse is omitted with its state.
            { "invalid-parent", "vendor=value", false },
            { Parent.Replace('-', '\0'), "vendor=value", false },
            { Parent[..^1] + "\0", "vendor=value", false },
            { Parent.ToUpperInvariant(), "vendor=value", false },
            { "ff" + Parent[2..], "vendor=value", false },
            { "00-" + new string('0', 32) + Parent[35..], "vendor=value", false },
            { Parent[..36] + new string('0', 16) + Parent[52..], "vendor=value", false },
            { Parent + "-01", "vendor=value", false },
            { Parent[..^1], "vendor=value", false },
            { Parent.Replace('-', '_'), "vendor=value", false },
            { Parent[..10] + "g" + Parent[11..], "vendor=value", false },
            // State that PostgreSQL text cannot store, or that W3C does not require
            // propagating, is omitted while a valid parent is retained.
            { Parent, "vendor=\0", true },
            { Parent, "vendor=a\nother=b", true },
            { Parent, "vendor=é", true },
            { Parent, "vendor=" + new string('x', 506), true },
        };

    [Theory]
    [MemberData(nameof(UnusableTraceContext))]
    public void UnusableTraceContextIsOmittedWithoutRejectingTheMessage(
        string parent,
        string? state,
        bool parentRetained
    )
    {
        var incoming = new IncomingMessage(
            Guid.NewGuid(),
            "exports",
            "render",
            1,
            Payload,
            traceParent: parent,
            traceState: state
        );
        var outgoing = new OutgoingMessage(
            Guid.NewGuid(),
            "exports",
            "render",
            1,
            Payload,
            traceParent: parent,
            traceState: state
        );

        foreach (var (traceParent, traceState) in Trace(incoming, outgoing))
        {
            Assert.Equal(parentRetained ? parent : null, traceParent);
            Assert.Null(traceState);
        }
    }

    public static TheoryData<string, string?> UsableTraceContext =>
        new()
        {
            { Parent, null },
            { Parent, "" },
            { Parent, "vendor=value" },
            { Parent, "congo=t61rcWkgMzE,\trojo=00f067aa0ba902b7 " },
            { "fe" + Parent[2..], "vendor=" + new string('~', 505) },
        };

    [Theory]
    [MemberData(nameof(UsableTraceContext))]
    public void UsableTraceContextIsRetainedUnchanged(string parent, string? state)
    {
        var incoming = new IncomingMessage(
            Guid.NewGuid(),
            "exports",
            "render",
            1,
            Payload,
            traceParent: parent,
            traceState: state
        );
        var outgoing = OutgoingMessage.FromPayload(
            Guid.NewGuid(),
            "exports",
            "render",
            1,
            new { a = 1 },
            new JsonSerializerOptions(),
            traceParent: parent,
            traceState: state
        );

        foreach (var (traceParent, traceState) in Trace(incoming, outgoing))
        {
            Assert.Equal(parent, traceParent);
            Assert.Equal(state, traceState);
        }
    }

    [Fact]
    public void StateWithoutAParentIsOmitted()
    {
        var incoming = new IncomingMessage(
            Guid.NewGuid(),
            "exports",
            "render",
            1,
            Payload,
            traceState: "vendor=value"
        );
        var outgoing = new OutgoingMessage(
            Guid.NewGuid(),
            "exports",
            "render",
            1,
            Payload,
            traceState: "vendor=value"
        );

        foreach (var (traceParent, traceState) in Trace(incoming, outgoing))
        {
            Assert.Null(traceParent);
            Assert.Null(traceState);
        }
    }

    private static (string? Parent, string? State)[] Trace(
        IncomingMessage incoming,
        OutgoingMessage outgoing
    ) => [(incoming.TraceParent, incoming.TraceState), (outgoing.TraceParent, outgoing.TraceState)];
}
