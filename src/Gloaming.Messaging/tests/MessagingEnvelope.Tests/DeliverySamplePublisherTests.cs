using System.Text.Json;
using Confluent.Kafka;
using Gloaming.Samples.Messaging.Worker.Transport;

namespace Gloaming.Messaging.Envelope.Tests;

// How the delivery sample builds its Kafka producer, on the client's own mock broker.
public sealed class DeliverySamplePublisherTests
{
    // A host's linger longer than the publisher's five seconds would fail the publication.
    [Fact]
    public async Task KafkaProducer_WhenTheHostSetsALinger_SendsARecordWithoutWaitingForIt()
    {
        var config = new ProducerConfig { LingerMs = 60_000 };
        config.Set("test.mock.num.brokers", "1");
        using var producer = KafkaExportPublisher.CreateProducer(config);

        await new KafkaExportPublisher(producer, "exports.render").PublishAsync(
            new OutgoingMessage(
                Guid.NewGuid(),
                "exports.render",
                "exports.render",
                1,
                JsonElement.Parse("{}")
            ),
            TestContext.Current.CancellationToken
        );
    }
}
