using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Testcontainers.Kafka;

namespace Gloaming.Tests.Infrastructure;

public sealed class KafkaFixture : IAsyncLifetime
{
    private readonly KafkaContainer _broker = new KafkaBuilder(
        "apache/kafka:4.4.0@sha256:833b867a9585a141da455dc2b57431c65cbccb27f11c91f694444cca9f777e0f"
    )
        // A new group's first member is assigned at once instead of after three seconds.
        .WithEnvironment("KAFKA_GROUP_INITIAL_REBALANCE_DELAY_MS", "0")
        .Build();

    public string BootstrapServers => _broker.GetBootstrapAddress();

    public async ValueTask InitializeAsync() => await _broker.StartAsync();

    public async ValueTask DisposeAsync() => await _broker.DisposeAsync();

    /// <summary>A private one-partition topic, so each proof reads only its own records.</summary>
    public async Task<string> TopicAsync()
    {
        string topic = "exports.render." + Guid.NewGuid().ToString("N");
        using var admin = new AdminClientBuilder(
            new AdminClientConfig { BootstrapServers = BootstrapServers }
        ).Build();
        await admin.CreateTopicsAsync([
            new TopicSpecification
            {
                Name = topic,
                NumPartitions = 1,
                ReplicationFactor = 1,
            },
        ]);
        return topic;
    }

    /// <summary>
    /// A group member whose session expires six seconds after its process stops heartbeating,
    /// the broker's minimum, so a crashed member's partition is reassigned quickly.
    /// </summary>
    public ConsumerConfig Consumer(string group) =>
        new()
        {
            BootstrapServers = BootstrapServers,
            GroupId = group,
            AutoOffsetReset = AutoOffsetReset.Earliest,
            SessionTimeoutMs = 6000,
            HeartbeatIntervalMs = 1000,
        };
}
