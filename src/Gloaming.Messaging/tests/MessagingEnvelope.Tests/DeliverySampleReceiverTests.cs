using System.Text.Json;
using Confluent.Kafka;
using Gloaming.Messaging.Kafka;
using Gloaming.Samples.Messaging.Rendering;
using Gloaming.Samples.Messaging.Worker.Transport;

namespace Gloaming.Messaging.Envelope.Tests;

// What the delivery sample's receivers refuse before a delivery reaches the inbox. That a broker
// then rejects the delivery is in MessagingDelivery.IntegrationTests.
public sealed class DeliverySampleReceiverTests
{
    private const string V1 = """
        {"ExportRequestId":"5fb412d3-828b-42ca-8f43-ed760517d213","Pages":3}
        """;

    [Theory]
    [InlineData("{}")]
    [InlineData(V1)]
    public void RenderCommand_WithoutTheFieldsOfItsSchemaVersion_IsRejected(string payload) =>
        Assert.Throws<InvalidDataException>(() =>
            RenderExportHandler.Validate(
                new(Guid.NewGuid(), "exports", "exports.render", 2, JsonElement.Parse(payload))
            )
        );

    // The envelope is valid; the sample's own admission refuses its version.
    [Fact]
    public void KafkaRecord_WithAnUnsupportedSchemaVersion_IsRejected()
    {
        var message = new OutgoingMessage(
            Guid.NewGuid(),
            "exports.render",
            "exports.render",
            3,
            JsonElement.Parse(V1)
        );
        var record = new ConsumeResult<byte[], byte[]>
        {
            Message = KafkaEnvelope.ToMessage(message, "exports", recordKey: null, activity: null),
        };

        Assert.Throws<InvalidDataException>(() => KafkaRenderReceiver.Parse(record));
    }

    // Without a usable committed position, the reset policy decides whether a failed record is
    // received again, so the host must choose it.
    [Fact]
    public void KafkaConsumer_WithoutAnExplicitResetPolicy_IsRejectedOnCreation()
    {
        var failure = Assert.Throws<ArgumentException>(() =>
            KafkaRenderReceiver.CreateConsumer(
                new ConsumerConfig { GroupId = "g" },
                "exports.render"
            )
        );

        Assert.Equal("config", failure.ParamName);
    }
}
