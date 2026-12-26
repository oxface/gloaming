using System.Diagnostics;
using System.Text.Json;
using static Gloaming.Messaging.Envelope.Tests.EnvelopeSamples;

namespace Gloaming.Messaging.Envelope.Tests;

// What every transport package's mapping does with an envelope, so that a receiver gets and refuses
// the same on each broker. Each package's own tests hold its names and forms on the wire.
public abstract class EnvelopeBehaviour
{
    protected abstract EnvelopeDelivery Deliver(
        OutgoingMessage message,
        string producerKey,
        Activity? activity
    );

    private EnvelopeDelivery Deliver() => Deliver(Complete(), "exports", activity: null);

    [Fact]
    public void Envelope_WithEveryValue_IsReadBackUnchanged()
    {
        var read = Deliver(Complete("""{"Title":"é ☃","Pages":3}"""), "exports", activity: null)
            .Read("exports");

        Assert.Equal(MessageId, read.MessageId);
        Assert.Equal("exports", read.ProducerKey);
        Assert.Equal("exports.render", read.MessageName);
        Assert.Equal(2, read.SchemaVersion);
        Assert.Equal("""{"Title":"é ☃","Pages":3}""", read.Payload.GetRawText());
        Assert.Equal("tenant-ä", read.TenantKey);
        Assert.Equal("conversation", read.CorrelationId);
        Assert.Equal("cause", read.CausationId);
        Assert.Equal(Parent, read.TraceParent);
        Assert.Equal("vendor=x", read.TraceState);
    }

    [Fact]
    public void Envelope_WithoutOptionalValues_IsReadBackWithoutThem()
    {
        var read = Deliver(Minimal(), "exports", activity: null).Read("exports");

        Assert.Null(read.TenantKey);
        Assert.Null(read.CorrelationId);
        Assert.Null(read.CausationId);
        Assert.Null(read.TraceParent);
        Assert.Null(read.TraceState);
    }

    // The mapping's own limits. A broker or client can have a lower one for some values.
    [Fact]
    public void Envelope_WithEveryValueAtItsLimit_IsReadBackUnchanged()
    {
        string longest = new('ä', 256);
        string state = "vendor=" + new string('x', 505);
        var message = new OutgoingMessage(
            MessageId,
            "exports.route",
            longest,
            int.MaxValue,
            JsonElement.Parse("1", default),
            longest,
            longest,
            longest,
            Parent,
            state
        );

        var read = Deliver(message, longest, activity: null).Read(longest);

        Assert.Equal(longest, read.ProducerKey);
        Assert.Equal(longest, read.MessageName);
        Assert.Equal(int.MaxValue, read.SchemaVersion);
        Assert.Equal(longest, read.TenantKey);
        Assert.Equal(longest, read.CorrelationId);
        Assert.Equal(longest, read.CausationId);
        Assert.Equal(state, read.TraceState);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("vendor=new")]
    public void RetainedTraceContext_WithAPublishingActivity_IsReplacedAsAWhole(string? state)
    {
        using var activity = new Activity("publication").SetIdFormat(ActivityIdFormat.W3C);
        activity.TraceStateString = state;
        activity.Start();

        var read = Deliver(Complete(), "exports", activity).Read("exports");

        Assert.Equal(activity.Id, read.TraceParent);
        Assert.Equal(state, read.TraceState);
    }

    [Theory]
    [InlineData("no message ID", MessageEnvelopeFailure.InvalidMessageId)]
    [InlineData("message ID not a GUID", MessageEnvelopeFailure.InvalidMessageId)]
    [InlineData("empty message ID", MessageEnvelopeFailure.InvalidMessageId)]
    [InlineData("no producer", MessageEnvelopeFailure.UnexpectedProducer)]
    [InlineData("other producer", MessageEnvelopeFailure.UnexpectedProducer)]
    [InlineData("producer not UTF-8", MessageEnvelopeFailure.UnexpectedProducer)]
    [InlineData("no version", MessageEnvelopeFailure.InvalidSchemaVersion)]
    [InlineData("version zero", MessageEnvelopeFailure.InvalidSchemaVersion)]
    [InlineData("version negative", MessageEnvelopeFailure.InvalidSchemaVersion)]
    [InlineData("no message name", MessageEnvelopeFailure.InvalidText)]
    [InlineData("tenant empty", MessageEnvelopeFailure.InvalidText)]
    [InlineData("tenant too long", MessageEnvelopeFailure.InvalidText)]
    [InlineData("tenant not UTF-8", MessageEnvelopeFailure.InvalidText)]
    [InlineData("correlation blank", MessageEnvelopeFailure.InvalidText)]
    [InlineData("causation not UTF-8", MessageEnvelopeFailure.InvalidText)]
    [InlineData("body empty", MessageEnvelopeFailure.InvalidPayload)]
    [InlineData("body not JSON", MessageEnvelopeFailure.InvalidPayload)]
    [InlineData("body null", MessageEnvelopeFailure.InvalidPayload)]
    [InlineData("body not UTF-8", MessageEnvelopeFailure.InvalidPayload)]
    [InlineData("body with a NUL escape", MessageEnvelopeFailure.InvalidPayload)]
    public void Delivery_WithOneInvalidPart_IsRejectedWithThatPartAsTheReason(
        string defect,
        MessageEnvelopeFailure reason
    )
    {
        var delivery = Deliver();
        switch (defect)
        {
            case "no message ID":
                delivery.Remove("message-id");
                break;
            case "message ID not a GUID":
                delivery.ReplaceText("message-id", "42");
                break;
            case "empty message ID":
                delivery.ReplaceText("message-id", Guid.Empty.ToString());
                break;
            case "no producer":
                delivery.Remove("producer-module");
                break;
            case "other producer":
                delivery.ReplaceText("producer-module", "billing");
                break;
            case "producer not UTF-8":
                delivery.Replace("producer-module", [0xff]);
                break;
            case "no version":
                delivery.Remove("schema-version");
                break;
            case "version zero":
                delivery.SetSchemaVersion(0);
                break;
            case "version negative":
                delivery.SetSchemaVersion(-1);
                break;
            case "no message name":
                delivery.Remove("message-name");
                break;
            case "tenant empty":
                delivery.Replace("tenant-key", []);
                break;
            case "tenant too long":
                delivery.ReplaceText("tenant-key", new string('a', 257));
                break;
            case "tenant not UTF-8":
                delivery.Replace("tenant-key", [(byte)'a', 0xff]);
                break;
            case "correlation blank":
                delivery.ReplaceText("correlation-id", " ");
                break;
            case "causation not UTF-8":
                delivery.Replace("causation-id", [(byte)'a', 0xff]);
                break;
            case "body empty":
                delivery.Body = [];
                break;
            case "body not JSON":
                delivery.Body = "{"u8.ToArray();
                break;
            case "body null":
                delivery.Body = "null"u8.ToArray();
                break;
            case "body not UTF-8":
                delivery.Body = [(byte)'"', 0xff, (byte)'"'];
                break;
            // JSON that the envelope refuses, because a database can't store it.
            case "body with a NUL escape":
                delivery.Body = "\"\\u0000\""u8.ToArray();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(defect));
        }

        Assert.Equal(reason, delivery.Refusal("exports"));
    }

    [Fact]
    public void OptionalHeader_WithANullValue_IsReadAsAbsent()
    {
        var delivery = Deliver();
        delivery.Replace("tenant-key", null);

        Assert.Null(delivery.Read("exports").TenantKey);
    }

    [Fact]
    public void UnknownHeader_BesideTheEnvelope_IsIgnored()
    {
        var delivery = Deliver();
        delivery.Replace("x-application", [0xff]);

        Assert.Equal(MessageId, delivery.Read("exports").MessageId);
    }

    [Fact]
    public void HeaderName_InAnotherCase_IsUnknown()
    {
        var delivery = Deliver();
        delivery.Remove("tenant-key");
        delivery.ReplaceText("Tenant-Key", "tenant-ä");

        Assert.Null(delivery.Read("exports").TenantKey);
    }

    // Diagnostic metadata must not reject business work.
    [Theory]
    [InlineData("parent malformed", null, null)]
    [InlineData("parent not UTF-8", null, null)]
    [InlineData("state not UTF-8", Parent, null)]
    public void TraceContext_NotInW3CForm_IsDropped(string defect, string? parent, string? state)
    {
        var delivery = Deliver();
        switch (defect)
        {
            case "parent malformed":
                delivery.ReplaceText("traceparent", "not-a-parent");
                break;
            case "parent not UTF-8":
                delivery.Replace("traceparent", [0xff]);
                break;
            case "state not UTF-8":
                delivery.Replace("tracestate", [(byte)'v', 0xff]);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(defect));
        }

        var read = delivery.Read("exports");

        Assert.Equal(MessageId, read.MessageId);
        Assert.Equal(parent, read.TraceParent);
        Assert.Equal(state, read.TraceState);
    }

    [Fact]
    public void ProducerKey_BlankInTheSender_IsAnArgumentError()
    {
        var failure = Assert.Throws<ArgumentException>(() =>
            Deliver(Complete(), " ", activity: null)
        );

        Assert.Equal("producerKey", failure.ParamName);
    }

    // The receiver's own mistake must not look like a delivery to reject.
    [Fact]
    public void ProducerKey_BlankInTheReceiver_IsAnArgumentError()
    {
        var delivery = Deliver();

        var failure = Assert.Throws<ArgumentException>(() => delivery.Read(" "));

        Assert.Equal("producerKey", failure.ParamName);
    }
}
