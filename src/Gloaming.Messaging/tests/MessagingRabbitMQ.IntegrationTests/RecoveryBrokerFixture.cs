using Testcontainers.RabbitMq;

namespace Gloaming.Messaging.RabbitMQ.IntegrationTests;

// Native outage controls are isolated from all other RabbitMQ proofs.
public sealed class RecoveryBrokerFixture : IAsyncLifetime
{
    private readonly RabbitMqContainer _broker = new RabbitMqBuilder(
        "rabbitmq:4.3.6-management@sha256:54cb013d76cd1fd6c0a0708f34062ad61c452bb6f016b434c6c33f1a765d2b58"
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
