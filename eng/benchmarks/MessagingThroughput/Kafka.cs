using Confluent.Kafka;
using Confluent.Kafka.Admin;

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
