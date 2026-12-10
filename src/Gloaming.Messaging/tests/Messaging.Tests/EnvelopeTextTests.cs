using System.Text.Json;

namespace Gloaming.Messaging.Tests;

// PostgreSQL text cannot store NUL. Business metadata is rejected at construction; diagnostic
// trace context is omitted instead, so it never rejects otherwise valid work.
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
