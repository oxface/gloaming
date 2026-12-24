using System.Globalization;
using Confluent.Kafka;
using Gloaming.Messaging.Kafka;

namespace Gloaming.Messaging.Envelope.Tests;

internal sealed class KafkaDelivery(Message<byte[], byte[]> record) : EnvelopeDelivery
{
    public override byte[] Body
    {
        get => record.Value;
        set => record.Value = value;
    }

    public override void Remove(string name) => record.Headers.Remove(name);

    public override void Replace(string name, byte[]? value)
    {
        record.Headers.Remove(name);
        record.Headers.Add(name, value);
    }

    public override void SetSchemaVersion(int version) =>
        ReplaceText("schema-version", version.ToString(CultureInfo.InvariantCulture));

    public override IncomingMessage Read(string producerKey) =>
        KafkaEnvelope.Read(record, producerKey);
}
