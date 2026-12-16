using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Gloaming.Messaging.Hosting;

// The polling loop shared by the inbox and outbox workers. Each attempt resolves its operation
// in a fresh async scope that is disposed before any delay. Found work, including a recorded
// failure, re-polls at once; no work waits the idle delay. An exception means the operation knows
// no durable outcome: it is logged and waits the failure delay.
// Resolution failures and faults the operation could not confirm escape the loop to native
// host supervision without another poll; requested shutdown stops the loop without a fault.
internal abstract class SequentialWorker<TOperation>(
    IServiceScopeFactory scopes,
    PollingDelays delays
) : BackgroundService
    where TOperation : notnull
{
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        // Resolve once before the loop: unsupported model/provider and missing bindings fail
        // startup. This scope is discarded; every attempt needs its own context.
        await using (var scope = scopes.CreateAsyncScope())
            ValidateBindings(scope.ServiceProvider);

        await base.StartAsync(cancellationToken);
    }

    protected sealed override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            TimeSpan delay;
            await using (var scope = scopes.CreateAsyncScope())
            {
                // Resolve outside the retry catch so dependency/configuration failures remain visible.
                var operation = scope.ServiceProvider.GetRequiredService<TOperation>();
                try
                {
                    delay = await AttemptAsync(scope.ServiceProvider, operation, stoppingToken)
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

    // Resolves every binding an attempt needs, in the discarded startup scope.
    protected virtual void ValidateBindings(IServiceProvider services) =>
        _ = services.GetRequiredService<TOperation>();

    // Runs one attempt with the attempt scope's services and reports whether it found work.
    protected abstract Task<bool> AttemptAsync(
        IServiceProvider services,
        TOperation operation,
        CancellationToken cancellationToken
    );

    // Identifies faults whose durable outcome the operation could not confirm; they stop the worker.
    protected abstract bool IsUnconfirmed(Exception failure);

    protected abstract void LogUnconfirmed(Exception failure);

    protected abstract void LogFailure(Exception failure);
}
