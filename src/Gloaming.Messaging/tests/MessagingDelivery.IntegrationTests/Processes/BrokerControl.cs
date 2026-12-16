using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.Delivery.IntegrationTests.Processes;

// Outages on the suite's shared broker. Only BrokerRecoveryTests uses them, and its collection
// runs alone.
internal sealed class BrokerControl(RabbitMqFixture broker)
{
    internal string ConnectionString => broker.ConnectionString;

    internal Task StopApplicationAsync(CancellationToken cancellation) =>
        ControlAsync(["rabbitmqctl", "stop_app"], cancellation);

    internal Task StartApplicationAsync(CancellationToken cancellation) =>
        ControlAsync(["rabbitmqctl", "start_app"], cancellation);

    private async Task ControlAsync(string[] command, CancellationToken cancellation)
    {
        var result = await broker.ExecAsync(command, cancellation);
        Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
    }
}
