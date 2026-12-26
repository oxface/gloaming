using System.Diagnostics;
using System.Text;
using Gloaming.Messaging.RabbitMQ;
using RabbitMQ.Client;
using static Gloaming.Messaging.Envelope.Tests.EnvelopeSamples;

namespace Gloaming.Messaging.Envelope.Tests;

// The shared behaviour on AMQP properties, and what only AMQP has: its properties, and headers with
// types.
public sealed class RabbitMqEnvelopeTests : EnvelopeBehaviour
{
    protected override EnvelopeDelivery Deliver(
        OutgoingMessage message,
        string producerKey,
        Activity? activity
    ) =>
        new RabbitMqDelivery(
            RabbitMqEnvelope.ToProperties(message, producerKey, activity),
            Encoding.UTF8.GetBytes(message.Payload.GetRawText())
        );

    // Literal names: queued messages and other services depend on them, so a rename must fail here.
    [Fact]
    public void Message_WithEveryValue_IsWrittenUnderTheFixedNames()
    {
        var properties = RabbitMqEnvelope.ToProperties(Complete(), "exports", activity: null);

        Assert.True(properties.Persistent);
        Assert.Equal("application/json", properties.ContentType);
        Assert.Equal("5b0f3f5e-0d0b-4a53-9a29-6f8a7e3c1d42", properties.MessageId);
        Assert.Equal("exports.render", properties.Type);
        Assert.Equal("conversation", properties.CorrelationId);
        Assert.Equal(
            new Dictionary<string, object?>
            {
                ["producer-module"] = "exports",
                ["schema-version"] = 2,
                ["tenant-key"] = "tenant-ä",
                ["causation-id"] = "cause",
                ["traceparent"] = Parent,
                ["tracestate"] = "vendor=x",
            },
            properties.Headers
        );
    }

    [Fact]
    public void Message_WithoutOptionalValues_IsWrittenWithTheRequiredHeadersOnly()
    {
        var properties = RabbitMqEnvelope.ToProperties(Minimal(), "exports", activity: null);

        Assert.False(properties.IsCorrelationIdPresent());
        Assert.Equal(
            new Dictionary<string, object?>
            {
                ["producer-module"] = "exports",
                ["schema-version"] = 2,
            },
            properties.Headers
        );
    }

    [Theory]
    [InlineData("no headers", MessageEnvelopeFailure.UnexpectedProducer)]
    [InlineData("producer not text", MessageEnvelopeFailure.UnexpectedProducer)]
    [InlineData("version as text", MessageEnvelopeFailure.InvalidSchemaVersion)]
    [InlineData("tenant not text", MessageEnvelopeFailure.InvalidText)]
    public void Delivery_WithoutHeadersOrWithOneOfAnotherType_IsRejected(
        string defect,
        MessageEnvelopeFailure reason
    )
    {
        var properties = RabbitMqEnvelope.ToProperties(Complete(), "exports", activity: null);
        var headers = properties.Headers!;
        switch (defect)
        {
            case "no headers":
                properties.ClearHeaders();
                break;
            case "producer not text":
                headers["producer-module"] = 7;
                break;
            case "version as text":
                headers["schema-version"] = "2"u8.ToArray();
                break;
            case "tenant not text":
                headers["tenant-key"] = 7;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(defect));
        }

        var failure = Assert.Throws<MessageEnvelopeException>(() =>
            RabbitMqEnvelope.Read(properties, "{}"u8.ToArray(), "exports")
        );

        Assert.Equal(reason, failure.Reason);
    }

    // Unlike a tenant key, trace context is diagnostic, so the delivery is still read.
    [Fact]
    public void TraceContext_NotText_IsDropped()
    {
        var properties = RabbitMqEnvelope.ToProperties(Complete(), "exports", activity: null);
        properties.Headers!["traceparent"] = 42;
        properties.Headers["tracestate"] = false;

        var read = RabbitMqEnvelope.Read(properties, "{}"u8.ToArray(), "exports");

        Assert.Equal(MessageId, read.MessageId);
        Assert.Null(read.TraceParent);
        Assert.Null(read.TraceState);
    }
}
