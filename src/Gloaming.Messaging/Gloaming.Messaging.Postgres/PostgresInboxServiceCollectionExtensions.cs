using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Postgres;

/// <summary>Optional registration of the PostgreSQL inbox roles under a store key.</summary>
/// <remarks>Each method only binds an object that can also be constructed directly to its role under
/// <c>TStore</c>; none starts a worker or creates a table.</remarks>
public static class PostgresInboxServiceCollectionExtensions
{
    /// <summary>Registers retained intake into one inbox table. Requires no handler, outbox, publisher
    /// or worker.</summary>
    /// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="table">The inbox table.</param>
    /// <returns>The same service collection.</returns>
    public static IServiceCollection AddPostgresInbox<TStore>(
        this IServiceCollection services,
        StorageTable table
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        var inbox = new PostgresInbox<TStore>(table);

        services.TryAddSingleton<IInbox<TStore>>(inbox);
        return services;
    }

    /// <summary>Registers bounded dead-letter inspection and conditional retry for one inbox table.
    /// Authorize each invocation in consumer code.</summary>
    /// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="table">The inbox table.</param>
    /// <returns>The same service collection.</returns>
    public static IServiceCollection AddPostgresInboxDeadLetters<TStore>(
        this IServiceCollection services,
        StorageTable table
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        var deadLetters = new PostgresInboxDeadLetters<TStore>(table);

        services.TryAddSingleton<IInboxDeadLetters<TStore>>(deadLetters);
        return services;
    }

    /// <summary>Registers scoped processing for one inbox table; the caller passes each step its
    /// subscription's handler.</summary>
    /// <remarks>
    /// Each step runs in the caller's ReadCommitted transaction. Does not start a worker or create
    /// tables. A subscription's failure policy is the <see cref="IInboxFailurePolicy{TStore}"/> keyed
    /// by its subscription key, resolved from the processor's scope after a handler failure. A
    /// container holds one processor per store: a second registration for the same store throws rather
    /// than dropping its options.
    /// </remarks>
    /// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="table">The inbox table.</param>
    /// <param name="options">The default retry delay.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="InvalidOperationException">A processor is already registered for
    /// <typeparamref name="TStore"/>.</exception>
    public static IServiceCollection AddPostgresInboxProcessor<TStore>(
        this IServiceCollection services,
        StorageTable table,
        InboxProcessingOptions options
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(options);
        _ = PostgresSql.Quote(table);
        PostgresInboxProcessor<TStore>.ValidateOptions(options);
        if (
            services.Any(item =>
                item.ServiceType == typeof(IInboxProcessor<TStore>) && !item.IsKeyedService
            )
        )
            throw new InvalidOperationException(
                "An inbox processor is already registered for this store."
            );

        services.AddScoped<IInboxProcessor<TStore>>(provider => new PostgresInboxProcessor<TStore>(
            table,
            options,
            subscriptionKey =>
                provider.GetKeyedService<IInboxFailurePolicy<TStore>>(subscriptionKey),
            provider.GetService<ILogger<PostgresInboxProcessor<TStore>>>()
        ));
        return services;
    }
}
