using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Gloaming.Messaging.Hosting;

// The polling loop shared by the inbox and outbox workers. Each attempt resolves what it calls
// in a fresh async scope that is disposed before any delay. Found work, including a recorded
// failure, re-polls at once; no work waits the idle delay. An exception means the operation knows
// no durable outcome: it is logged and waits the failure delay.
// Resolution failures and faults the attempt could not confirm escape the loop to native
// host supervision without another poll; requested shutdown stops the loop without a fault.
internal abstract class SequentialWorker<TAttempt>(
    IServiceScopeFactory scopes,
    PollingDelays delays
) : BackgroundService
    where TAttempt : notnull
{
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        // Resolve once before the loop: unsupported model/provider and missing bindings fail
        // startup. This scope is discarded; every attempt needs its own context.
        await using (var scope = scopes.CreateAsyncScope())
            _ = Resolve(scope.ServiceProvider);

        await base.StartAsync(cancellationToken);
    }

    protected sealed override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            TimeSpan delay;
            await using (var scope = scopes.CreateAsyncScope())
            {
                // Resolve outside the retry catch so dependency/configuration failures escape.
                var attempt = Resolve(scope.ServiceProvider);
                try
                {
                    delay = await AttemptAsync(scope.ServiceProvider, attempt, stoppingToken)
                        ? TimeSpan.Zero
                        : delays.Idle;
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception failure) when (IsUnconfirmed(failure))
                {
                    if (stoppingToken.IsCancellationRequested)
                        return;

                    LogUnconfirmed(failure);
                    throw;
                }
                catch (Exception failure)
                {
                    LogFailure(failure);
                    delay = delays.Failure;
                }
            }

            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, stoppingToken);
        }
    }

    // Resolves everything one attempt calls. Startup calls it once in the discarded scope.
    protected abstract TAttempt Resolve(IServiceProvider services);

    // Runs one attempt with the attempt scope's services and reports whether it found work.
    protected abstract Task<bool> AttemptAsync(
        IServiceProvider services,
        TAttempt attempt,
        CancellationToken cancellationToken
    );

    // Identifies faults whose durable outcome the attempt that just threw could not confirm;
    // they stop the worker.
    protected abstract bool IsUnconfirmed(Exception failure);

    protected abstract void LogUnconfirmed(Exception failure);

    protected abstract void LogFailure(Exception failure);
}
