using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Gloaming.Messaging.Hosting;

// The polling loop of every worker. Each attempt resolves what it calls in a fresh async scope,
// disposed before any delay. Every exception of an attempt, its scope included, is reported to the
// logger and waits the failure delay, so that one store's faults, or a logger's, never stop the
// host's other workers.
// Startup has proven the registrations, so a later failure to resolve comes from a consumer's
// factory. Requested shutdown stops the loop without a fault.
internal abstract class SequentialWorker(
    IServiceScopeFactory scopes,
    WorkerPollingOptions polling,
    TimeProvider timeProvider
) : BackgroundService
{
    // Task.Delay cuts a shorter delay to zero, and the loop would spin.
    private static readonly TimeSpan MinDelay = TimeSpan.FromMilliseconds(1);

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
                    Report(failure);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception failure)
            {
                Report(failure);
                delay = polling.FailureDelay;
            }

            if (delay > TimeSpan.Zero)
                await Task.Delay(delay < MinDelay ? MinDelay : delay, timeProvider, stoppingToken);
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
    // confirm its failure accounting or completion, an error otherwise. Call Report instead, because
    // the host's logger can throw. A case that writes more than one entry writes each through Report,
    // so that a logger that throws at one still gets the others.
    protected abstract void LogFailure(Exception failure);

    // Logs what the host's logger threw as one error entry, whatever its type. LogFailure would read
    // an exception type of this library as an attempt's outcome, and can write through Report again.
    protected abstract void LogLoggerFault(Exception fault);

    // Logs an attempt's exception.
    protected void Report(Exception failure) => Report(() => LogFailure(failure));

    // Writes one entry, and then the logger's own exception if it throws at that, because it can
    // refuse one entry and take the next. The refused entry is gone, also when it named a message
    // whose outcome is unconfirmed. What the logger throws at its own exception is dropped: the
    // worker has no other place to report to, and an exception that left the loop would end it.
    protected void Report(Action writeEntry)
    {
        try
        {
            writeEntry();
        }
        catch (Exception loggerFault)
        {
            try
            {
                LogLoggerFault(loggerFault);
            }
            catch (Exception)
            {
                // The next failed attempt comes to the logger again.
            }
        }
    }

    // A cancellation that shutdown asked for is not a failure to log.
    protected static bool IsReportable(Exception failure, CancellationToken stoppingToken) =>
        failure is not OperationCanceledException || !stoppingToken.IsCancellationRequested;
}
