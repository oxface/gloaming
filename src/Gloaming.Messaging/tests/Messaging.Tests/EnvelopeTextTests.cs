using System.Text.Json;

namespace Gloaming.Messaging.Tests;

// PostgreSQL text cannot store NUL, and providers cannot encode an unpaired surrogate as UTF-8.
// Business metadata is rejected at construction; diagnostic trace context is omitted instead, so
// it never rejects otherwise valid work.
public sealed class EnvelopeTextTests
{
    private const string Parent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";

    private static readonly JsonElement Payload = JsonSerializer.SerializeToElement(new { a = 1 });

    // Gloaming.Json's TextAdmissionTests prove the rule itself: every NUL position, each unpaired
    // surrogate shape, surrogate-pair counting and the 256-code-unit bound. These rows prove that
    // each envelope field is admitted by that rule and names itself in the rejection.
    public static TheoryData<string, string> IdentityFields =>
        new()
        {
            { "incoming", "producerKey" },
            { "incoming", "messageName" },
            { "incoming", "tenantKey" },
            { "incoming", "correlationId" },
            { "incoming", "causationId" },
            { "outgoing", "routeKey" },
            { "outgoing", "messageName" },
            { "outgoing", "tenantKey" },
            { "outgoing", "correlationId" },
            { "outgoing", "causationId" },
        };

    [Theory]
    [MemberData(nameof(IdentityFields))]
    public void EnvelopeTextField_OnConstruction_IsAdmittedOnlyWithinTheTextRuleAndNamedWhenRejected(
        string envelope,
        string field
    )
    {
        string longest = new('k', 256);
        Assert.Equal(longest, Read(envelope, field, longest));

        foreach (
            (string bad, string reason) in new[]
            {
                ("ab\0cd", "Text cannot contain NUL characters"),
                ("ab\ud800cd", "Text cannot contain an unpaired surrogate"),
                (longest + "k", "Text cannot exceed 256 UTF-16 code units."),
            }
        )
        {
            var rejection = Assert.Throws<ArgumentException>(() => Read(envelope, field, bad));
            Assert.Equal(field, rejection.ParamName);
            Assert.StartsWith(reason, rejection.Message, StringComparison.Ordinal);
        }
    }

    private static string? Read(string envelope, string field, string value)
    {
        if (envelope == "incoming")
        {
            var message = new IncomingMessage(
                Guid.NewGuid(),
                field == "producerKey" ? value : "exports",
                field == "messageName" ? value : "render",
                1,
                Payload,
                field == "tenantKey" ? value : "alpha",
                field == "correlationId" ? value : "conversation",
                field == "causationId" ? value : "cause"
            );
            return field switch
            {
                "producerKey" => message.ProducerKey,
                "messageName" => message.MessageName,
                "tenantKey" => message.TenantKey,
                "correlationId" => message.CorrelationId,
                _ => message.CausationId,
            };
        }

        var outgoing = OutgoingMessage.FromPayload(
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
        return field switch
        {
            "routeKey" => outgoing.RouteKey,
            "messageName" => outgoing.MessageName,
            "tenantKey" => outgoing.TenantKey,
            "correlationId" => outgoing.CorrelationId,
            _ => outgoing.CausationId,
        };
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
    public void TraceParentOrState_Unusable_IsOmittedWithoutRejectingTheEnvelope(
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
    public void TraceContext_Usable_IsRetainedUnchanged(string parent, string? state)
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
    public void TraceState_WithoutAParent_IsOmitted()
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
