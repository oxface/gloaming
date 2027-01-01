using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Hosting;

/// <summary>The optional due-intent worker.</summary>
public static class DueIntentServiceCollectionExtensions
{
    /// <summary>Registers a sequential worker that releases this module's due intents into its
    /// outbox.</summary>
    /// <remarks>
    /// The worker goes round the scopes that <see cref="IDueIntentScopeSource{TStore}"/> lists. Each
    /// attempt takes one of them in a fresh service scope: it begins one transaction from
    /// <see cref="IInboxTransactionSource{TStore}"/>, releases one batch with
    /// <see cref="IDueIntents{TStore}.ReleaseAsync"/>, commits and disposes the transaction. It
    /// does nothing else in that transaction, and never runs the release or the commit a second time.
    /// Startup fails when any of the three services is not registered.
    /// The next attempt follows at once while the round has scopes left or has released anything,
    /// after <see cref="WorkerPollingOptions.IdleDelay"/> when a whole round released nothing, and
    /// after <see cref="WorkerPollingOptions.FailureDelay"/> when the attempt threw. A scope whose
    /// release threw is tried again in the next round, after the others.
    /// An occurrence is due by the host's clock: the <see cref="TimeProvider"/> registered in the
    /// container, or the system provider when none is, which also times the delays. The worker is a
    /// singleton, so register it as a singleton too: a scoped registration fails startup under scope
    /// validation, and otherwise one instance lives as long as the host.
    /// Does not stage, suppress or plan occurrences, delete closed ones, or publish what it released:
    /// the outbox's dispatcher does that.
    /// Each call adds a worker, so a second call for the same store polls beside the first.
    /// </remarks>
    /// <typeparam name="TStore">The key naming the module's due-intent registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="options">The polling delays.</param>
    /// <param name="batchSize">The most occurrences that one attempt releases, at least 1. Their rows
    /// stay locked until its transaction ends.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A delay in <paramref name="options"/> is zero
    /// or negative, or longer than <see cref="int.MaxValue"/> milliseconds, or
    /// <paramref name="batchSize"/> is less than 1.</exception>
    public static IServiceCollection AddDueIntentWorker<TStore>(
        this IServiceCollection services,
        WorkerPollingOptions options,
        int batchSize = 100
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        options.Admit(nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);

        services.AddSingleton<IHostedService>(provider => new DueIntentWorker<TStore>(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<ILogger<DueIntentWorker<TStore>>>(),
            options,
            batchSize,
            provider.GetService<TimeProvider>() ?? TimeProvider.System
        ));

        return services;
    }
}
