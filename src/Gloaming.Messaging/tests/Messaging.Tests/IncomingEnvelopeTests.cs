using System.Text;
using Gloaming.Messaging.TransportAuthoring;

namespace Gloaming.Messaging.Tests;

public sealed class IncomingEnvelopeTests
{
    [Fact]
    public void Body_HoldingAPayload_ReachesTheMessage()
    {
        var message = Read("""{"value":1}"""u8.ToArray(), "report.render");

        Assert.Equal(1, message.Payload.GetProperty("value").GetInt32());
    }

    // From the third case on the body parses. The message refuses the payload of two of them, one
    // because a database can't store it, and the name that the last one is built with.
    [Theory]
    [InlineData("", "report.render", MessageEnvelopeFailure.InvalidPayload)]
    [InlineData("{", "report.render", MessageEnvelopeFailure.InvalidPayload)]
    [InlineData("null", "report.render", MessageEnvelopeFailure.InvalidPayload)]
    [InlineData("\"\\u0000\"", "report.render", MessageEnvelopeFailure.InvalidPayload)]
    [InlineData("""{"a":1,"a":2}""", "report.render", MessageEnvelopeFailure.InvalidPayload)]
    [InlineData("{}", " ", MessageEnvelopeFailure.InvalidText)]
    public void Delivery_ThatIsNoValidMessage_IsRefusedWithItsReason(
        string body,
        string messageName,
        MessageEnvelopeFailure reason
    )
    {
        var refused = Assert.Throws<MessageEnvelopeException>(() =>
            Read(Encoding.UTF8.GetBytes(body), messageName)
        );

        Assert.Equal(reason, refused.Reason);
        Assert.NotNull(refused.InnerException);
    }

    // The parser does not validate UTF-8 inside a string, so the message refuses it.
    [Fact]
    public void Body_ThatIsNotUtf8_IsRefusedAsInvalidPayload()
    {
        var refused = Assert.Throws<MessageEnvelopeException>(() =>
            Read([(byte)'"', 0xff, (byte)'"'], "report.render")
        );

        Assert.Equal(MessageEnvelopeFailure.InvalidPayload, refused.Reason);
    }

    private static IncomingMessage Read(byte[] body, string messageName) =>
        IncomingEnvelope.Read(
            body,
            Guid.NewGuid(),
            "sales",
            messageName,
            schemaVersion: 1,
            tenantKey: null,
            correlationId: null,
            causationId: null,
            traceParent: null,
            traceState: null
        );
}
