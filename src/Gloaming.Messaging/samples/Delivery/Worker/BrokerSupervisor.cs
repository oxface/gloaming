using Microsoft.Extensions.Hosting;

namespace Gloaming.Samples.Messaging.Worker;

// Fail-stop: an unexpected terminal broker loss, which the session logs, sets exit code 1 and stops
// the host. The host's own stop is the intentional stop, so teardown never counts as a loss.
internal sealed class BrokerSupervisor(BrokerSession broker, IHostApplicationLifetime lifetime)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await broker.WaitForTerminalShutdownAsync(lifetime.ApplicationStopping);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        Environment.ExitCode = 1;
        lifetime.StopApplication();
    }
}
