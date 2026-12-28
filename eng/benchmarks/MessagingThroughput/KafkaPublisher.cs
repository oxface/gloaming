using System.Diagnostics;
using System.Text;
using Confluent.Kafka;
using Gloaming.Messaging;
using Gloaming.Messaging.Kafka;

namespace MessagingThroughput;

// The publisher of the Delivery sample: acks=all, idempotent, returns on Persisted.
internal sealed class KafkaPublisher(Sink sink, IProducer<byte[], byte[]> producer, string topic)
    : IMessagePublisher
{
    public long PublishTicks;

    public async Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken)
    {
        long start = Stopwatch.GetTimestamp();
        var record = KafkaEnvelope.ToMessage(
            message,
            Db.Producer,
            Encoding.UTF8.GetBytes(message.MessageId.ToString()),
            Activity.Current
        );
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(TimeSpan.FromSeconds(5));
        var report = await producer.ProduceAsync(topic, record, bounded.Token);
        if (report.Status != PersistenceStatus.Persisted)
            throw new InvalidOperationException($"Kafka reported {report.Status}.");

        long end = Stopwatch.GetTimestamp();
        Interlocked.Add(ref PublishTicks, end - start);
        if (sink.Published is not null)
            sink.Published[message.MessageId] = end;
        sink.Add(message.MessageId);
    }
}
