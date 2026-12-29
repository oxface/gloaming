using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Gloaming.Messaging.Kafka;

namespace MessagingThroughput;

internal static class Kafka
{
    public static async Task<string> TopicAsync(int partitions = 8)
    {
        string topic = "bench." + Guid.NewGuid().ToString("N");
        using var admin = new AdminClientBuilder(
            new AdminClientConfig { BootstrapServers = Containers.KafkaBootstrap }
        ).Build();
        await admin.CreateTopicsAsync([
            new TopicSpecification
            {
                Name = topic,
                NumPartitions = partitions,
                ReplicationFactor = 1,
            },
        ]);
        await Task.Delay(500);
        return topic;
    }

    public static async Task DeleteAsync(string topic)
    {
        using var admin = new AdminClientBuilder(
            new AdminClientConfig { BootstrapServers = Containers.KafkaBootstrap }
        ).Build();
        await admin.DeleteTopicsAsync([topic]);
    }

    // Acknowledged by all replicas and idempotent. A null linger leaves the client's default of 5 ms.
    public static IProducer<byte[], byte[]> Producer(double? linger)
    {
        var config = new ProducerConfig
        {
            BootstrapServers = Containers.KafkaBootstrap,
            Acks = Acks.All,
            EnableIdempotence = true,
        };
        if (linger is not null)
            config.LingerMs = linger;
        return new ProducerBuilder<byte[], byte[]>(config).Build();
    }

    // The ID of each record of a topic, and whether the group's committed position has passed the
    // record. The topic belongs to one run, and its workers have stopped.
    public static IEnumerable<(Guid Id, bool Passed)> Read(
        string topic,
        int partitions,
        string group,
        long records
    )
    {
        using var consumer = new ConsumerBuilder<byte[], byte[]>(
            new ConsumerConfig
            {
                BootstrapServers = Containers.KafkaBootstrap,
                GroupId = group,
                EnableAutoCommit = false,
                EnableAutoOffsetStore = false,
            }
        ).Build();
        var timeout = TimeSpan.FromSeconds(10);
        var parts = Enumerable
            .Range(0, partitions)
            .Select(p => new TopicPartition(topic, p))
            .ToArray();
        var positions = consumer
            .Committed(parts, timeout)
            .ToDictionary(
                p => p.TopicPartition,
                p => p.Offset == Offset.Unset ? 0 : p.Offset.Value
            );
        consumer.Assign(parts.Select(p => new TopicPartitionOffset(p, Offset.Beginning)));
        for (long i = 0; i < records; i++)
        {
            var record = consumer.Consume(timeout)
                ?? throw new TimeoutException("Could not verify the whole topic.");
            var message = KafkaEnvelope.Read(record.Message, Db.Producer);
            yield return (
                message.MessageId,
                record.Offset.Value < positions[record.TopicPartition]
            );
        }
    }

    public static long Count(string topic, int partitions = 8)
    {
        using var consumer = new ConsumerBuilder<byte[], byte[]>(
            new ConsumerConfig { BootstrapServers = Containers.KafkaBootstrap, GroupId = "count" }
        ).Build();
        long total = 0;
        for (int p = 0; p < partitions; p++)
        {
            var marks = consumer.QueryWatermarkOffsets(
                new TopicPartition(topic, p),
                TimeSpan.FromSeconds(10)
            );
            total += marks.High - marks.Low;
        }

        return total;
    }
}
