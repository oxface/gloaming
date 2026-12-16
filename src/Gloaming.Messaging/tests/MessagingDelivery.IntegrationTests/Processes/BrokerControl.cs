using System.Text.Json;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.Delivery.IntegrationTests.Processes;

// Outages and alarms on the suite's shared broker. Only BrokerRecoveryTests uses them, and its
// collection runs alone.
internal sealed class BrokerControl(RabbitMqFixture broker)
{
    internal string ConnectionString => broker.ConnectionString;

    internal Task StopApplicationAsync(CancellationToken cancellation) =>
        ControlAsync(["rabbitmqctl", "stop_app"], cancellation);

    internal Task StartApplicationAsync(CancellationToken cancellation) =>
        ControlAsync(["rabbitmqctl", "start_app"], cancellation);

    internal Task BlockPublicationAsync(CancellationToken cancellation) =>
        ControlAsync(
            ["rabbitmqctl", "set_vm_memory_high_watermark", "absolute", "1"],
            cancellation
        );

    internal Task UnblockPublicationAsync(CancellationToken cancellation) =>
        ControlAsync(["rabbitmqctl", "set_vm_memory_high_watermark", "0.4"], cancellation);

    internal async Task<long> MessageCountAsync(string queue, CancellationToken cancellation)
    {
        string output = await ControlAsync(
            ["rabbitmqctl", "--quiet", "list_queues", "name", "messages", "--formatter", "json"],
            cancellation
        );
        using var document = JsonDocument.Parse(output);
        return document
            .RootElement.EnumerateArray()
            .Single(row => row.GetProperty("name").GetString() == queue)
            .GetProperty("messages")
            .GetInt64();
    }

    private async Task<string> ControlAsync(string[] command, CancellationToken cancellation)
    {
        var result = await broker.ExecAsync(command, cancellation);
        Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
        return result.Stdout;
    }
}
