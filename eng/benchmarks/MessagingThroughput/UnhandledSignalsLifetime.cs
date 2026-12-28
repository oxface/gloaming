using Microsoft.Extensions.Hosting;

namespace MessagingThroughput;

// The generic host's own lifetime turns Ctrl+C into a stop of that host, and the measurement around
// it would go on. With this one a signal ends the program.
internal sealed class UnhandledSignalsLifetime : IHostLifetime
{
    public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
