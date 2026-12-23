using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Gloaming.Messaging.RabbitMQ;
using RabbitMQ.Client;

namespace Gloaming.Messaging.RabbitMQ.IntegrationTests;

public sealed class EnvelopeTests
{
    private const string Parent = "00-12345678901234567890123456789012-1234567890123456-01";

    private static readonly Guid MessageId = Guid.Parse("5b0f3f5e-0d0b-4a53-9a29-6f8a7e3c1d42");

    // Literal names: queued messages and other services depend on them, so a rename must fail here.
    [Fact]
    public void Message_WithEveryValue_IsWrittenUnderTheFixedNames()
    {
        var properties = RabbitMqEnvelope.ToProperties(
            Outgoing("tenant-a", "conversation", "cause", Parent, "vendor=x"),
            "exports",
            activity: null
        );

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
                ["tenant-key"] = "tenant-a",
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
        var properties = RabbitMqEnvelope.ToProperties(Outgoing(), "exports", activity: null);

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

    [Fact]
    public void RetainedTraceContext_WithAPublishingActivity_IsReplacedAsAWhole()
    {
        using var activity = new Activity("publication").SetIdFormat(ActivityIdFormat.W3C).Start();

        var properties = RabbitMqEnvelope.ToProperties(
            Outgoing(traceParent: Parent, traceState: "vendor=old"),
            "exports",
            activity
        );

        Assert.Equal(activity.Id, properties.Headers!["traceparent"]);
        Assert.DoesNotContain("tracestate", properties.Headers);
    }

    [Fact]
    public void Delivery_WithTheFixedNames_IsReadIntoItsEnvelope()
    {
        var read = RabbitMqEnvelope.Read(Delivery(), """{"Pages":3}"""u8.ToArray(), "exports");

        Assert.Equal(MessageId, read.MessageId);
        Assert.Equal("exports", read.ProducerKey);
        Assert.Equal("exports.render", read.MessageName);
        Assert.Equal(2, read.SchemaVersion);
        Assert.Equal("""{"Pages":3}""", read.Payload.GetRawText());
        Assert.Equal("tenant-ä", read.TenantKey);
        Assert.Equal("conversation", read.CorrelationId);
        Assert.Equal("cause", read.CausationId);
        Assert.Equal(Parent, read.TraceParent);
        Assert.Equal("vendor=x", read.TraceState);
    }

    [Theory]
    [InlineData("no message ID", RabbitMqEnvelopeFailure.InvalidMessageId)]
    [InlineData("message ID not a GUID", RabbitMqEnvelopeFailure.InvalidMessageId)]
    [InlineData("empty message ID", RabbitMqEnvelopeFailure.InvalidMessageId)]
    [InlineData("no headers", RabbitMqEnvelopeFailure.UnexpectedProducer)]
    [InlineData("other producer", RabbitMqEnvelopeFailure.UnexpectedProducer)]
    [InlineData("producer not text", RabbitMqEnvelopeFailure.UnexpectedProducer)]
    [InlineData("producer not UTF-8", RabbitMqEnvelopeFailure.UnexpectedProducer)]
    [InlineData("no version", RabbitMqEnvelopeFailure.InvalidSchemaVersion)]
    [InlineData("version as text", RabbitMqEnvelopeFailure.InvalidSchemaVersion)]
    [InlineData("version zero", RabbitMqEnvelopeFailure.InvalidSchemaVersion)]
    [InlineData("no message name", RabbitMqEnvelopeFailure.InvalidText)]
    [InlineData("blank correlation", RabbitMqEnvelopeFailure.InvalidText)]
    [InlineData("tenant not text", RabbitMqEnvelopeFailure.InvalidText)]
    [InlineData("tenant not UTF-8", RabbitMqEnvelopeFailure.InvalidText)]
    [InlineData("body not JSON", RabbitMqEnvelopeFailure.InvalidPayload)]
    [InlineData("body null", RabbitMqEnvelopeFailure.InvalidPayload)]
    [InlineData("body not UTF-8", RabbitMqEnvelopeFailure.InvalidPayload)]
    public void Delivery_WithOneInvalidPart_IsRejectedWithThatPartAsTheReason(
        string defect,
        RabbitMqEnvelopeFailure reason
    )
    {
        var properties = Delivery();
        var headers = properties.Headers!;
        byte[] body = "{}"u8.ToArray();
        switch (defect)
        {
            case "no message ID":
                properties.ClearMessageId();
                break;
            case "message ID not a GUID":
                properties.MessageId = "42";
                break;
            case "empty message ID":
                properties.MessageId = Guid.Empty.ToString();
                break;
            case "no headers":
                properties.ClearHeaders();
                break;
            case "other producer":
                headers["producer-module"] = "billing"u8.ToArray();
                break;
            case "producer not text":
                headers["producer-module"] = 7;
                break;
            case "producer not UTF-8":
                headers["producer-module"] = new byte[] { 0xff };
                break;
            case "no version":
                headers.Remove("schema-version");
                break;
            case "version as text":
                headers["schema-version"] = "2"u8.ToArray();
                break;
            case "version zero":
                headers["schema-version"] = 0;
                break;
            case "no message name":
                properties.ClearType();
                break;
            case "blank correlation":
                properties.CorrelationId = " ";
                break;
            case "tenant not text":
                headers["tenant-key"] = 7;
                break;
            case "tenant not UTF-8":
                headers["tenant-key"] = new byte[] { (byte)'a', 0xff };
                break;
            case "body not JSON":
                body = "{"u8.ToArray();
                break;
            case "body null":
                body = "null"u8.ToArray();
                break;
            case "body not UTF-8":
                body = [(byte)'"', 0xff, (byte)'"'];
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(defect));
        }

        var failure = Assert.Throws<RabbitMqEnvelopeException>(() =>
            RabbitMqEnvelope.Read(properties, body, "exports")
        );

        Assert.Equal(reason, failure.Reason);
    }

    // The receiver's own mistake must not look like a delivery to reject.
    [Fact]
    public void ProducerKey_BlankInTheReceiver_IsAnArgumentError()
    {
        var failure = Assert.Throws<ArgumentException>(() =>
            RabbitMqEnvelope.Read(Delivery(), "{}"u8.ToArray(), " ")
        );

        Assert.Equal("producerKey", failure.ParamName);
    }

    private static OutgoingMessage Outgoing(
        string? tenantKey = null,
        string? correlationId = null,
        string? causationId = null,
        string? traceParent = null,
        string? traceState = null
    ) =>
        OutgoingMessage.FromPayload(
            MessageId,
            "exports.render",
            "exports.render",
            2,
            new { Pages = 3 },
            new JsonSerializerOptions(),
            tenantKey,
            correlationId,
            causationId,
            traceParent,
            traceState
        );

    // What a receiver gets: the broker returns text headers as UTF-8 bytes.
    private static BasicProperties Delivery() =>
        new()
        {
            MessageId = MessageId.ToString(),
            Type = "exports.render",
            CorrelationId = "conversation",
            Headers = new Dictionary<string, object?>
            {
                ["producer-module"] = "exports"u8.ToArray(),
                ["schema-version"] = 2,
                ["tenant-key"] = Encoding.UTF8.GetBytes("tenant-ä"),
                ["causation-id"] = "cause"u8.ToArray(),
                ["traceparent"] = Encoding.UTF8.GetBytes(Parent),
                ["tracestate"] = "vendor=x"u8.ToArray(),
            },
        };
}
