using Testcontainers.RabbitMq;

namespace Gloaming.Messaging.Delivery.IntegrationTests.Processes;

// Dedicated to this sequential test class: a native outage must not affect other proofs.
public sealed class BrokerRecoveryFixture : IAsyncLifetime
{
    private readonly RabbitMqContainer broker = new RabbitMqBuilder(
        "rabbitmq:4.3.6-management@sha256:54cb013d76cd1fd6c0a0708f34062ad61c452bb6f016b434c6c33f1a765d2b58"
    ).Build();

    internal string ConnectionString => broker.GetConnectionString();

    public async ValueTask InitializeAsync() => await broker.StartAsync();

    internal Task StopApplicationAsync(CancellationToken cancellation) =>
        ControlAsync(["rabbitmqctl", "stop_app"], cancellation);

    internal Task StartApplicationAsync(CancellationToken cancellation) =>
        ControlAsync(["rabbitmqctl", "start_app"], cancellation);

    private async Task ControlAsync(string[] command, CancellationToken cancellation)
    {
        var result = await broker.ExecAsync(command, cancellation);
        Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
    }

    public async ValueTask DisposeAsync() => await broker.DisposeAsync();
}
