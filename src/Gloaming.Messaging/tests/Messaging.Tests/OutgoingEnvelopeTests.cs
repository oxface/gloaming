using System.Diagnostics;
using System.Text.Json;
using Gloaming.Messaging.TransportAuthoring;

namespace Gloaming.Messaging.Tests;

public sealed class OutgoingEnvelopeTests
{
    private const string Retained = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";

    private static readonly OutgoingMessage Message = new(
        Guid.NewGuid(),
        "sales.route",
        "report.render",
        1,
        JsonElement.Parse("{}", default),
        traceParent: Retained,
        traceState: "vendor=retained"
    );

    [Fact]
    public void TraceContext_WithoutAPublishingActivity_IsTheMessages() =>
        Assert.Equal(
            new(Retained, "vendor=retained"),
            OutgoingEnvelope.TraceContext(Message, activity: null)
        );

    [Fact]
    public void TraceContext_WithAPublishingActivity_IsTheActivitysAlsoWhereItHasNoState()
    {
        using var activity = new Activity("publication").SetIdFormat(ActivityIdFormat.W3C);
        activity.Start();

        Assert.Equal(new(activity.Id, null), OutgoingEnvelope.TraceContext(Message, activity));
    }
}
