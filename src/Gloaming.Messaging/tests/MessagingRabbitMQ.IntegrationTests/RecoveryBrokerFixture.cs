using Testcontainers.RabbitMq;

namespace Gloaming.Messaging.RabbitMQ.IntegrationTests;

// Native outage controls are isolated from all other RabbitMQ proofs.
public sealed class RecoveryBrokerFixture : IAsyncLifetime
{
    private readonly RabbitMqContainer _broker = new RabbitMqBuilder(
        "rabbitmq:4.4.2-management@sha256:55a4d0c7057da93a9888eaba861745a673c863b6fd161e2bb01f0de4802c1df5"
    ).Build();
    internal string ConnectionString => _broker.GetConnectionString();

    public async ValueTask InitializeAsync() => await _broker.StartAsync();

    internal Task StopAsync(CancellationToken token) => ControlAsync(["stop_app"], token);

    internal Task StartAsync(CancellationToken token) => ControlAsync(["start_app"], token);

    // A memory alarm blocks publishing connections until the watermark is restored.
    internal Task BlockPublicationAsync(CancellationToken token) =>
        ControlAsync(["set_vm_memory_high_watermark", "absolute", "1"], token);

    internal Task UnblockPublicationAsync(CancellationToken token) =>
        ControlAsync(["set_vm_memory_high_watermark", "0.4"], token);

    private async Task ControlAsync(string[] command, CancellationToken token)
    {
        var result = await _broker.ExecAsync(["rabbitmqctl", .. command], token);
        Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
    }

    public async ValueTask DisposeAsync() => await _broker.DisposeAsync();
}
