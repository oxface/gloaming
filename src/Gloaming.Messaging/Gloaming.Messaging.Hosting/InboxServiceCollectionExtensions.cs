using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Hosting;

/// <summary>The optional inbox worker.</summary>
public static class InboxServiceCollectionExtensions
{
    /// <summary>Registers a sequential worker for one subscription of a registered processor.</summary>
    /// <remarks>
    /// Each attempt resolves <see cref="IInboxProcessor{TStore}"/>, the subscription's keyed
    /// <see cref="IInboxHandler{TStore}"/> and <see cref="IInboxTransactionSource{TStore}"/> in a
    /// fresh scope. It begins one transaction from the source, runs one processing step in it,
    /// commits when the step returns and disposes the transaction either way; it never runs the
    /// step or the commit a second time; the next attempt, after the failure delay when this one
    /// threw, starts in a fresh scope. Startup fails when any of the three is not registered;
    /// register the handler with
    /// <see cref="MessagingServiceCollectionExtensions.AddInboxHandler{TStore, THandler}"/>.
    /// Does not create schemas or establish trusted tenants.
    /// Each call adds a worker, so a second call for the same store polls beside the first.
    /// The worker waits on the <see cref="TimeProvider"/> registered in the container, or on the
    /// system provider when none is. The worker is a singleton, so register it as a singleton too: a
    /// scoped registration fails startup under scope validation, and otherwise one instance lives as
    /// long as the host.
    /// </remarks>
    /// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="subscriptionKey">The subscription to process.</param>
    /// <param name="options">The polling delays.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A delay in <paramref name="options"/> is zero
    /// or negative, or longer than <see cref="int.MaxValue"/> milliseconds.</exception>
    /// <exception cref="ArgumentException"><see cref="MessagingStorageRules.AdmitKey"/> refuses
    /// <paramref name="subscriptionKey"/>.</exception>
    public static IServiceCollection AddInboxWorker<TStore>(
        this IServiceCollection services,
        string subscriptionKey,
        WorkerPollingOptions options
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        MessagingStorageRules.AdmitKey(subscriptionKey, nameof(subscriptionKey));
        ArgumentNullException.ThrowIfNull(options);

        var delays = PollingDelays.Create(options.IdleDelay, options.FailureDelay, nameof(options));

        services.AddSingleton<IHostedService>(provider => new InboxWorker<TStore>(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<ILogger<InboxWorker<TStore>>>(),
            subscriptionKey,
            delays,
            provider.GetService<TimeProvider>() ?? TimeProvider.System
        ));

        return services;
    }
}
