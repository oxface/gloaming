using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging;

/// <summary>Subscription-keyed inbox handler registration and each store's failure policies.</summary>
/// <remarks>A module that owns a handler or policy registers it here without referencing a worker
/// package. The storage packages' processor and dispatcher registrations resolve the policies; a
/// worker or the consumer's own loop resolves the keyed handler.</remarks>
public static class MessagingServiceCollectionExtensions
{
    /// <summary>Registers one scoped inbox failure policy for every subscription of the store.</summary>
    /// <remarks>Without a policy, handler and completion failures are retried after the configured
    /// delay. Unreadable deliveries are dead-lettered either way. The policy receives the
    /// subscription key in <see cref="InboxFailure.SubscriptionKey"/>; a store with several
    /// subscriptions branches on it.</remarks>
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

    /// <summary>Registers one scoped inbox handler for a subscription of the store.</summary>
    /// <remarks>Registered under the subscription key with native keyed DI. A second handler for the
    /// same store and subscription is rejected rather than selected arbitrarily. The inbox worker
    /// resolves the handler for its subscription and passes it to the processing step. The handler
    /// must establish admitted context before business queries.</remarks>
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

    /// <summary>Registers one scoped outbox failure policy for the store.</summary>
    /// <remarks>Without a policy, delayed retry continues indefinitely with durable
    /// observations.</remarks>
    /// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
    /// <typeparam name="TPolicy">The consumer policy.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="InvalidOperationException">A policy is already registered for this store.</exception>
    public static IServiceCollection AddOutboxFailurePolicy<TStore, TPolicy>(
        this IServiceCollection services
    )
        where TPolicy : class, IOutboxFailurePolicy<TStore>
    {
        ArgumentNullException.ThrowIfNull(services);
        if (
            services.Any(item =>
                item.ServiceType == typeof(IOutboxFailurePolicy<TStore>) && !item.IsKeyedService
            )
        )
            throw new InvalidOperationException(
                "An outbox failure policy is already registered for this store."
            );

        return services.AddScoped<IOutboxFailurePolicy<TStore>, TPolicy>();
    }
}
