using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging;

/// <summary>Registers inbox handlers by subscription key, each store's failure policies, and the
/// lists that its hosted workers go round.</summary>
/// <remarks>A module that owns a handler, a policy or one of these lists registers it here without
/// referencing a worker package. The storage packages' processor and dispatcher registrations
/// resolve the policies; a worker or the consumer's own loop resolves the keyed handler, and a worker
/// the lists of due-intent scopes, recurring generations and retention periods.</remarks>
public static class MessagingServiceCollectionExtensions
{
    /// <summary>Registers a fixed list of scopes as the store's
    /// <see cref="IDueIntentScopeSource{TStore}"/>.</summary>
    /// <remarks>For scopes that change while the host runs, register an
    /// <see cref="IDueIntentScopeSource{TStore}"/> of your own instead. Starts no
    /// worker.</remarks>
    /// <typeparam name="TStore">The key naming the module's due-intent registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="scopeKeys">The scopes to release, in the order in which a worker takes them. The
    /// list is copied.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentException"><see cref="MessagingStorageRules.AdmitKey"/> refuses one of
    /// <paramref name="scopeKeys"/>.</exception>
    /// <exception cref="InvalidOperationException">A scope source is already registered for this
    /// store.</exception>
    public static IServiceCollection AddDueIntentScopes<TStore>(
        this IServiceCollection services,
        IEnumerable<string> scopeKeys
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(scopeKeys);
        string[] copy = [.. scopeKeys];
        foreach (string scopeKey in copy)
            MessagingStorageRules.AdmitKey(scopeKey, nameof(scopeKeys));

        MessagingStorageRules.AdmitRegistration<IDueIntentScopeSource<TStore>>(services);

        return services.AddSingleton<IDueIntentScopeSource<TStore>>(
            new FixedDueIntentScopes<TStore>(copy)
        );
    }

    /// <summary>Registers a fixed list of generations as the store's
    /// <see cref="IRecurringGenerationSource{TStore}"/>.</summary>
    /// <remarks>For generations that change while the host runs, register an
    /// <see cref="IRecurringGenerationSource{TStore}"/> of your own instead. Writes nothing to the
    /// database: register each generation there once with
    /// <see cref="IRecurringIntents{TStore}.RegisterAsync"/>. Starts no worker.</remarks>
    /// <typeparam name="TStore">The key naming the module's recurring-intent registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="generations">The generations to plan, in the order in which a worker takes them. The
    /// list is copied.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentException"><paramref name="generations"/> contains null.</exception>
    /// <exception cref="InvalidOperationException">A generation source is already registered for this
    /// store.</exception>
    public static IServiceCollection AddRecurringGenerations<TStore>(
        this IServiceCollection services,
        IEnumerable<RecurringGeneration> generations
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(generations);
        RecurringGeneration[] copy = [.. generations];
        if (copy.Contains(null))
            throw new ArgumentException("List no null generation.", nameof(generations));

        MessagingStorageRules.AdmitRegistration<IRecurringGenerationSource<TStore>>(services);

        return services.AddSingleton<IRecurringGenerationSource<TStore>>(
            new FixedRecurringGenerations<TStore>(copy)
        );
    }

    /// <summary>Registers a fixed list of routes, each with its retention period, as the store's
    /// <see cref="IOutboxRetentionSource{TStore}"/>.</summary>
    /// <remarks>For routes or periods that change while the host runs, register an
    /// <see cref="IOutboxRetentionSource{TStore}"/> of your own instead. Starts no worker and
    /// deletes nothing.</remarks>
    /// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="routes">The routes whose dispatched messages are deleted, in the order in which
    /// a worker takes them. The list is copied.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentException"><paramref name="routes"/> contains null.</exception>
    /// <exception cref="InvalidOperationException">A source is already registered for this
    /// store.</exception>
    public static IServiceCollection AddOutboxRetentionRoutes<TStore>(
        this IServiceCollection services,
        IEnumerable<OutboxRetentionRoute> routes
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(routes);
        OutboxRetentionRoute[] copy = [.. routes];
        if (copy.Contains(null))
            throw new ArgumentException("List no null route.", nameof(routes));

        MessagingStorageRules.AdmitRegistration<IOutboxRetentionSource<TStore>>(services);

        return services.AddSingleton<IOutboxRetentionSource<TStore>>(
            new FixedOutboxRetentionRoutes<TStore>(copy)
        );
    }

    /// <summary>Registers a fixed list of lanes, each with its retention period, as the store's
    /// <see cref="IInboxRetentionSource{TStore}"/>.</summary>
    /// <remarks>For lanes or periods that change while the host runs, register an
    /// <see cref="IInboxRetentionSource{TStore}"/> of your own instead. Starts no worker and
    /// deletes nothing.</remarks>
    /// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="lanes">The lanes whose processed receipts are deleted, in the order in which a
    /// worker takes them. The list is copied.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentException"><paramref name="lanes"/> contains null.</exception>
    /// <exception cref="InvalidOperationException">A source is already registered for this
    /// store.</exception>
    public static IServiceCollection AddInboxRetentionLanes<TStore>(
        this IServiceCollection services,
        IEnumerable<InboxRetentionLane> lanes
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(lanes);
        InboxRetentionLane[] copy = [.. lanes];
        if (copy.Contains(null))
            throw new ArgumentException("List no null lane.", nameof(lanes));

        MessagingStorageRules.AdmitRegistration<IInboxRetentionSource<TStore>>(services);

        return services.AddSingleton<IInboxRetentionSource<TStore>>(
            new FixedInboxRetentionLanes<TStore>(copy)
        );
    }

    /// <summary>Registers a fixed list of scopes, each with its retention period, as the store's
    /// <see cref="IDueIntentRetentionSource{TStore}"/>.</summary>
    /// <remarks>For scopes or periods that change while the host runs, register an
    /// <see cref="IDueIntentRetentionSource{TStore}"/> of your own instead. Starts no worker and
    /// deletes nothing.</remarks>
    /// <typeparam name="TStore">The key naming the module's due-intent registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="scopes">The scopes whose released and suppressed due intents are deleted, in
    /// the order in which a worker takes them. The list is copied.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentException"><paramref name="scopes"/> contains null.</exception>
    /// <exception cref="InvalidOperationException">A source is already registered for this
    /// store.</exception>
    public static IServiceCollection AddDueIntentRetentionScopes<TStore>(
        this IServiceCollection services,
        IEnumerable<DueIntentRetentionScope> scopes
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(scopes);
        DueIntentRetentionScope[] copy = [.. scopes];
        if (copy.Contains(null))
            throw new ArgumentException("List no null scope.", nameof(scopes));

        MessagingStorageRules.AdmitRegistration<IDueIntentRetentionSource<TStore>>(services);

        return services.AddSingleton<IDueIntentRetentionSource<TStore>>(
            new FixedDueIntentRetentionScopes<TStore>(copy)
        );
    }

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
        MessagingStorageRules.AdmitRegistration<IInboxFailurePolicy<TStore>>(services);

        return services.AddScoped<IInboxFailurePolicy<TStore>, TPolicy>();
    }

    /// <summary>Registers one scoped inbox handler for a subscription of the store.</summary>
    /// <remarks>Registered under the subscription key with the framework's keyed services. A second
    /// handler for the same store and subscription is refused. The inbox worker resolves the
    /// handler for its subscription and passes it to the processing step. The handler must
    /// establish its tenant and other context before business queries.</remarks>
    /// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
    /// <typeparam name="THandler">The consumer handler.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="subscriptionKey">The subscription the handler processes.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentException"><see cref="MessagingStorageRules.AdmitKey"/> refuses
    /// <paramref name="subscriptionKey"/>.</exception>
    /// <exception cref="InvalidOperationException">A handler is already registered for this store
    /// and subscription.</exception>
    public static IServiceCollection AddInboxHandler<TStore, THandler>(
        this IServiceCollection services,
        string subscriptionKey
    )
        where THandler : class, IInboxHandler<TStore>
    {
        ArgumentNullException.ThrowIfNull(services);
        MessagingStorageRules.AdmitKey(subscriptionKey, nameof(subscriptionKey));

        MessagingStorageRules.AdmitRegistration<IInboxHandler<TStore>>(services, subscriptionKey);

        return services.AddKeyedScoped<IInboxHandler<TStore>, THandler>(subscriptionKey);
    }

    /// <summary>Registers one scoped outbox failure policy for the store.</summary>
    /// <remarks>Without a policy, a failed publication is retried after the configured delay
    /// without end.</remarks>
    /// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
    /// <typeparam name="TPolicy">The consumer policy.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="InvalidOperationException">A policy is already registered for this
    /// store.</exception>
    public static IServiceCollection AddOutboxFailurePolicy<TStore, TPolicy>(
        this IServiceCollection services
    )
        where TPolicy : class, IOutboxFailurePolicy<TStore>
    {
        ArgumentNullException.ThrowIfNull(services);
        MessagingStorageRules.AdmitRegistration<IOutboxFailurePolicy<TStore>>(services);

        return services.AddScoped<IOutboxFailurePolicy<TStore>, TPolicy>();
    }
}
