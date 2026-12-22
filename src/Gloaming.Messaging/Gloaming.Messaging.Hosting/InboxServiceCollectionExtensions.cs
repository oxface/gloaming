using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Hosting;

/// <summary>Subscription-keyed inbox handler registration, the store's failure policy and the optional inbox worker.</summary>
public static class InboxServiceCollectionExtensions
{
    /// <summary>Registers one scoped policy for every subscription of the store; omission retries
    /// handler and completion failures after the configured delay. Unreadable deliveries are
    /// dead-lettered either way.</summary>
    /// <remarks>The policy receives the subscription key in <see cref="InboxFailure.SubscriptionKey"/>;
    /// a store with several subscriptions branches on it.</remarks>
    /// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
    /// <typeparam name="TPolicy">The consumer policy.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="InvalidOperationException">A policy is already registered for this store.</exception>
    public static IServiceCollection AddInboxFailurePolicy<TStore, TPolicy>(
        this IServiceCollection services
    )
        where TPolicy : class, IInboxFailurePolicy<TStore>
    {
        ArgumentNullException.ThrowIfNull(services);
        if (
            services.Any(item =>
                item.ServiceType == typeof(IInboxFailurePolicy<TStore>) && !item.IsKeyedService
            )
        )
            throw new InvalidOperationException(
                "An inbox failure policy is already registered for this store."
            );

        return services.AddScoped<IInboxFailurePolicy<TStore>, TPolicy>();
    }

    /// <summary>Registers one scoped handler; conflicting registrations reject rather than select arbitrarily.</summary>
    /// <remarks>The inbox worker resolves it for its subscription and passes it to the processing step. The
    /// handler must establish admitted context before business queries.</remarks>
    /// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
    /// <typeparam name="THandler">The consumer handler.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="subscriptionKey">The subscription the handler processes.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="InvalidOperationException">A handler is already registered for this store and subscription.</exception>
    public static IServiceCollection AddInboxHandler<TStore, THandler>(
        this IServiceCollection services,
        string subscriptionKey
    )
        where THandler : class, IInboxHandler<TStore>
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(subscriptionKey);

        if (
            services.Any(item =>
                item.ServiceType == typeof(IInboxHandler<TStore>)
                && item.IsKeyedService
                && Equals(item.ServiceKey, subscriptionKey)
            )
        )
            throw new InvalidOperationException(
                "An inbox handler is already registered for this store/subscription."
            );

        return services.AddKeyedScoped<IInboxHandler<TStore>, THandler>(subscriptionKey);
    }

    /// <summary>Registers a sequential worker for one subscription of a registered processor.</summary>
    /// <remarks>
    /// Each attempt resolves <see cref="IInboxProcessor{TStore}"/>, the subscription's keyed
    /// <see cref="IInboxHandler{TStore}"/> and <see cref="IInboxTransactionSource{TStore}"/> in a
    /// fresh scope. It begins one transaction from the source, runs one processing step in it,
    /// commits when the step returns and disposes the transaction either way; it never runs the
    /// step or the commit a second time; the next attempt, after the failure delay when this one
    /// threw, starts in a fresh scope. Startup fails when any of the three is not registered.
    /// Does not create schemas or establish trusted tenants.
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
    public static IServiceCollection AddInboxWorker<TStore>(
        this IServiceCollection services,
        string subscriptionKey,
        WorkerPollingOptions options
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(subscriptionKey);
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
