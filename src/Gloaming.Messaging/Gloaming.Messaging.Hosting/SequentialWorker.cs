using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Gloaming.Messaging.Hosting;

// The polling loop of both workers. Each attempt resolves what it calls in a fresh async scope,
// disposed before any delay. Every exception of an attempt, its scope included, is logged and
// waits the failure delay, so that one store's faults never stop the host's other workers.
// Startup has proven the registrations, so a later failure to resolve comes from a consumer's
// factory. Requested shutdown stops the loop without a fault.
internal abstract class SequentialWorker(
    IServiceScopeFactory scopes,
    WorkerPollingOptions polling,
    TimeProvider timeProvider
) : BackgroundService
{
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        // Resolve once before the loop: unsupported model/provider and missing bindings fail
        // startup. This scope is discarded; every attempt needs its own context.
        await using (var scope = scopes.CreateAsyncScope())
            RequireServices(scope.ServiceProvider);

        await base.StartAsync(cancellationToken);
    }

    protected sealed override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            TimeSpan delay = polling.FailureDelay;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                try
                {
                    delay = await AttemptAsync(scope.ServiceProvider, stoppingToken) switch
                    {
                        true => TimeSpan.Zero,
                        false => polling.IdleDelay,
                        null => polling.FailureDelay,
                    };
                }
                catch (Exception failure) when (IsReportable(failure, stoppingToken))
                {
                    // Before the scope is disposed: a disposal that fails too would replace it.
                    LogFailure(failure);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception failure)
            {
                LogFailure(failure);
                delay = polling.FailureDelay;
            }

            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, timeProvider, stoppingToken);
        }
    }

    // Resolves everything one attempt calls, so that a missing registration fails startup.
    protected abstract void RequireServices(IServiceProvider services);

    // Resolves and runs one attempt and reports whether it found work, or null when it failed and
    // the failure is logged already, by the attempt or by what it called.
    protected abstract Task<bool?> AttemptAsync(
        IServiceProvider services,
        CancellationToken cancellationToken
    );

    // Logs an attempt's exception before the failure delay: critical when the operation could not
    // confirm its failure accounting or completion, an error otherwise.
    protected abstract void LogFailure(Exception failure);

    // A cancellation that shutdown asked for is not a failure to log.
    protected static bool IsReportable(Exception failure, CancellationToken stoppingToken) =>
        failure is not OperationCanceledException || !stoppingToken.IsCancellationRequested;
}
