using System.Diagnostics;
using System.Text;
using Confluent.Kafka;
using Gloaming.Messaging.Kafka;
using static Gloaming.Messaging.Envelope.Tests.EnvelopeSamples;

namespace Gloaming.Messaging.Envelope.Tests;

// The shared behaviour on Kafka records, and what only Kafka has: names and text on the wire, the
// record key, and headers that repeat.
public sealed class KafkaEnvelopeTests : EnvelopeBehaviour
{
    protected override EnvelopeDelivery Deliver(
        OutgoingMessage message,
        string producerKey,
        Activity? activity
    ) => new KafkaDelivery(KafkaEnvelope.ToMessage(message, producerKey, null, activity));

    // Literal names and text: Kafka keeps records, and other services read them, so a change must
    // fail here.
    [Fact]
    public void Record_WithEveryValue_IsWrittenUnderTheFixedNames()
    {
        var record = Record(Complete());

        Assert.Equal("""{"Pages":3}"""u8.ToArray(), record.Value);
        Assert.Equal(
            [
                ("message-id", "5b0f3f5e-0d0b-4a53-9a29-6f8a7e3c1d42"),
                ("message-name", "exports.render"),
                ("producer-module", "exports"),
                ("schema-version", "2"),
                ("tenant-key", "tenant-ä"),
                ("correlation-id", "conversation"),
                ("causation-id", "cause"),
                ("traceparent", Parent),
                ("tracestate", "vendor=x"),
            ],
            Written(record)
        );
    }

    [Fact]
    public void Record_WithoutOptionalValues_IsWrittenWithTheRequiredHeadersOnly() =>
        Assert.Equal(
            ["message-id", "message-name", "producer-module", "schema-version"],
            Written(Record(Minimal())).Select(header => header.Name)
        );

    [Theory]
    [InlineData(new byte[] { 0x00, 0xff })]
    [InlineData(null)]
    public void RecordKey_ChosenByTheCaller_IsWrittenAsGiven(byte[]? key) =>
        Assert.Equal(key, KafkaEnvelope.ToMessage(Minimal(), "exports", key, activity: null).Key);

    [Theory]
    [InlineData("message-id", MessageEnvelopeFailure.InvalidMessageId)]
    [InlineData("producer-module", MessageEnvelopeFailure.UnexpectedProducer)]
    [InlineData("schema-version", MessageEnvelopeFailure.InvalidSchemaVersion)]
    [InlineData("message-name", MessageEnvelopeFailure.InvalidText)]
    [InlineData("tenant-key", MessageEnvelopeFailure.InvalidText)]
    [InlineData("correlation-id", MessageEnvelopeFailure.InvalidText)]
    [InlineData("causation-id", MessageEnvelopeFailure.InvalidText)]
    public void Header_RepeatedWithTheSameValue_IsRejected(
        string name,
        MessageEnvelopeFailure reason
    )
    {
        var record = Record(Complete());
        record.Headers.Add(name, record.Headers.GetLastBytes(name));

        Assert.Equal(reason, Refusal(record));
    }

    // Client instrumentation appends the context of its own send span.
    [Fact]
    public void TraceHeaders_Repeated_AreReadFromTheLast()
    {
        const string sent = "00-12345678901234567890123456789012-6543210987654321-01";
        var record = Record(Complete());
        record.Headers.Add("traceparent", Encoding.UTF8.GetBytes(sent));
        record.Headers.Add("tracestate", "vendor=sent"u8.ToArray());

        var read = KafkaEnvelope.Read(record, "exports");

        Assert.Equal(sent, read.TraceParent);
        Assert.Equal("vendor=sent", read.TraceState);
    }

    // A send span that starts a new trace has no state, and the state before it is another trace's.
    [Fact]
    public void TraceState_BeforeARepeatedParent_IsDropped()
    {
        const string sent = "00-65432109876543210987654321098765-6543210987654321-01";
        var record = Record(Complete());
        record.Headers.Add("traceparent", Encoding.UTF8.GetBytes(sent));

        var read = KafkaEnvelope.Read(record, "exports");

        Assert.Equal(sent, read.TraceParent);
        Assert.Null(read.TraceState);
    }

    // Kafka keeps the order of headers, but a producer in another language chooses it.
    [Fact]
    public void TraceState_BeforeTheOnlyParent_IsRead()
    {
        var record = Record(Complete());
        record.Headers.Remove("traceparent");
        record.Headers.Add("traceparent", Encoding.UTF8.GetBytes(Parent));

        Assert.Equal("vendor=x", KafkaEnvelope.Read(record, "exports").TraceState);
    }

    [Theory]
    [InlineData("+2")]
    [InlineData(" 2")]
    [InlineData("2 ")]
    [InlineData("2\0")]
    [InlineData("٢")]
    [InlineData("")]
    [InlineData("2.0")]
    [InlineData("2147483648")]
    [InlineData("\0\0\0\u0002")]
    public void SchemaVersion_NotInDecimalDigits_IsRejected(string version)
    {
        var record = Record(Complete());
        record.Headers.Remove("schema-version");
        record.Headers.Add("schema-version", Encoding.UTF8.GetBytes(version));

        Assert.Equal(MessageEnvelopeFailure.InvalidSchemaVersion, Refusal(record));
    }

    // The shared suite holds this for the other headers. On RabbitMQ the client gives a receiver these
    // values already decoded, the version as a number and the others as text.
    [Theory]
    [InlineData("message-id", MessageEnvelopeFailure.InvalidMessageId)]
    [InlineData("schema-version", MessageEnvelopeFailure.InvalidSchemaVersion)]
    [InlineData("message-name", MessageEnvelopeFailure.InvalidText)]
    [InlineData("correlation-id", MessageEnvelopeFailure.InvalidText)]
    public void Header_NotUtf8Text_IsRejected(string name, MessageEnvelopeFailure reason)
    {
        var record = Record(Complete());
        record.Headers.Remove(name);
        record.Headers.Add(name, [(byte)'2', 0xff]);

        Assert.Equal(reason, Refusal(record));
    }

    [Fact]
    public void Record_WithoutHeaders_IsRejected()
    {
        var record = Record(Complete());
        record.Headers = null;

        Assert.Equal(MessageEnvelopeFailure.InvalidMessageId, Refusal(record));
    }

    // Kafka's deletion marker.
    [Fact]
    public void Record_WithoutAValue_IsRejected()
    {
        var record = Record(Complete());
        record.Value = null!;

        Assert.Equal(MessageEnvelopeFailure.InvalidPayload, Refusal(record));
    }

    private static Message<byte[], byte[]> Record(OutgoingMessage message) =>
        KafkaEnvelope.ToMessage(message, "exports", recordKey: null, activity: null);

    private static (string Name, string Text)[] Written(Message<byte[], byte[]> record) =>
        [
            .. record.Headers.Select(header =>
                (header.Key, Encoding.UTF8.GetString(header.GetValueBytes()))
            ),
        ];

    private static MessageEnvelopeFailure Refusal(Message<byte[], byte[]> record) =>
        Assert.Throws<MessageEnvelopeException>(() => KafkaEnvelope.Read(record, "exports")).Reason;
}
