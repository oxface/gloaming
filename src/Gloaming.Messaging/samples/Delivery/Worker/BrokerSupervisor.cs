using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Gloaming.Samples.Messaging.Worker;

// Fail-stop: an unexpected terminal broker loss sets exit code 1 and stops the host. The host's
// own stop is the intentional stop, so teardown never counts as a loss.
internal sealed partial class BrokerSupervisor(
    BrokerSession broker,
    IHostApplicationLifetime lifetime,
    ILogger<BrokerSupervisor> logger
) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        ShutdownEventArgs reason;
        try
        {
            reason = await broker.WaitForTerminalShutdownAsync(lifetime.ApplicationStopping);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        BrokerLost(logger, reason.Initiator, reason.ReplyCode);
        Environment.ExitCode = 1;
        lifetime.StopApplication();
    }

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Broker session lost ({Initiator}, code {ReplyCode}). Stopping with exit code 1."
    )]
    private static partial void BrokerLost(
        ILogger logger,
        ShutdownInitiator initiator,
        ushort replyCode
    );
}
