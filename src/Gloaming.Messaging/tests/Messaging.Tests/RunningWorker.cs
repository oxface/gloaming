using Gloaming.Messaging.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Gloaming.Messaging.Tests;

// The one worker of these services, on a clock that stands still. It starts with its first delay and
// is stopped at the end of the test.
internal sealed class RunningWorker : IAsyncDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly ServiceProvider _provider;
    private readonly BackgroundService _worker;
    private bool _started;

    public RunningWorker(IServiceCollection services, TimerSignallingTimeProvider clock)
    {
        Clock = clock;
        services.AddSingleton<TimeProvider>(clock);
        Logs.Install(services);
        _provider = services.BuildServiceProvider(validateScopes: true);
        _worker = (BackgroundService)_provider.GetRequiredService<IHostedService>();
    }

    public TimerSignallingTimeProvider Clock { get; }

    public RecordingLogs Logs { get; } = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // The next delay that the worker waits and that is one of these.
    public async Task<TimeSpan> DelayAsync(params IReadOnlyCollection<TimeSpan> delays)
    {
        if (!_started)
            await _worker.StartAsync(Token);

        _started = true;
        return await Clock.TimerStartedAsync(delays, Token).WaitAsync(Patience, Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _worker.StopAsync(Token).WaitAsync(Patience, Token);
        await _provider.DisposeAsync();
        Logs.Dispose();
    }
}
