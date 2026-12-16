using System.Data.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Hosting;

/// <summary>Subscription-keyed inbox handler and failure-policy registration, and the optional inbox worker.</summary>
public static class InboxServiceCollectionExtensions
{
    /// <summary>Registers scoped consumer classification of one subscription's handler and completion failures;
    /// omission retries them after the configured delay. Unreadable deliveries are dead-lettered either way.</summary>
    /// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
    /// <typeparam name="TPolicy">The consumer policy.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="subscriptionKey">The subscription the policy classifies.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="InvalidOperationException">A policy is already registered for this store and subscription.</exception>
    public static IServiceCollection AddInboxFailurePolicy<TStore, TPolicy>(
        this IServiceCollection services,
        string subscriptionKey
    )
        where TPolicy : class, IInboxFailurePolicy<TStore>
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(subscriptionKey);

        if (
            services.Any(item =>
                item.ServiceType == typeof(IInboxFailurePolicy<TStore>)
                && item.IsKeyedService
                && Equals(item.ServiceKey, subscriptionKey)
            )
        )
            throw new InvalidOperationException(
                "An inbox failure policy is already registered for this store/subscription."
            );

        return services.AddKeyedScoped<IInboxFailurePolicy<TStore>, TPolicy>(subscriptionKey);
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
    /// Each attempt resolves <see cref="IInboxProcessor{TStore}"/> and the subscription's keyed
    /// <see cref="IInboxHandler{TStore}"/> in a fresh scope, then calls <paramref name="inTransaction"/>
    /// with that scope's services and the processing step. The delegate begins a ReadCommitted transaction,
    /// awaits the step exactly once, then commits and returns the result. If the step throws, the delegate
    /// propagates the exception and rolls back or disposes the transaction. A delegate failure after
    /// <see cref="InboxProcessingResult.FailureRecorded"/> stops the worker without a retry; a failed
    /// commit may have persisted the accounting. A context-backed store can pass the EF adapter's body.
    /// Does not create schemas
    /// or establish trusted tenants.
    /// </remarks>
    /// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="subscriptionKey">The subscription to process.</param>
    /// <param name="options">The polling delays.</param>
    /// <param name="inTransaction">Runs one processing step in a transaction it begins and commits.</param>
    /// <returns>The same service collection.</returns>
    public static IServiceCollection AddInboxWorker<TStore>(
        this IServiceCollection services,
        string subscriptionKey,
        WorkerPollingOptions options,
        Func<
            IServiceProvider,
            Func<DbTransaction, Task<InboxProcessingResult>>,
            CancellationToken,
            Task<InboxProcessingResult>
        > inTransaction
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(subscriptionKey);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(inTransaction);

        var delays = PollingDelays.Create(options.IdleDelay, options.FailureDelay, nameof(options));

        services.AddSingleton<IHostedService>(provider => new InboxWorker<TStore>(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<ILogger<InboxWorker<TStore>>>(),
            subscriptionKey,
            delays,
            inTransaction
        ));

        return services;
    }
}
