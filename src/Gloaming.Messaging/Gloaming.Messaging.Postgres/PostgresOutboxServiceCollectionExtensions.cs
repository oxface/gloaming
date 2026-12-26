using Gloaming.Json;
using Gloaming.StorageVerification.StorageAuthoring;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Postgres;

/// <summary>Optional registration of the PostgreSQL outbox roles under a store key.</summary>
/// <remarks>Each method binds an object that can also be constructed directly to its role under
/// <c>TStore</c>, and records its table there for <c>VerifyGloamingStorageAsync</c>; none starts a
/// worker or creates a table.</remarks>
public static class PostgresOutboxServiceCollectionExtensions
{
    /// <summary>Registers scoped enqueue into one outbox table.</summary>
    /// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="table">The outbox table.</param>
    /// <param name="maxPayloadBytes">The most UTF-8 bytes of JSON text a payload can have.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxPayloadBytes"/> is not
    /// positive.</exception>
    /// <exception cref="InvalidOperationException">An outbox is already registered for
    /// <typeparamref name="TStore"/>.</exception>
    public static IServiceCollection AddPostgresOutbox<TStore>(
        this IServiceCollection services,
        StorageTable table,
        int maxPayloadBytes = JsonAdmission.DefaultMaxBytes
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPayloadBytes);

        _ = PostgresSql.Quote(table);
        MessagingStorageRules.AdmitRegistration<IOutbox<TStore>>(services);
        services.AddKeyedSingleton<IStorageVerification>(
            typeof(TStore),
            PostgresMessagingTables.Outbox(table)
        );
        services.AddScoped<IOutbox<TStore>>(_ => new PostgresOutbox<TStore>(
            table,
            maxPayloadBytes
        ));
        return services;
    }

    /// <summary>Registers scoped dead-letter inspection and conditional redrive for one outbox table;
    /// authorize each invocation in consumer code.</summary>
    /// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="table">The outbox table.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes.</exception>
    /// <exception cref="InvalidOperationException">A dead-letter reader is already registered for
    /// <typeparamref name="TStore"/>.</exception>
    public static IServiceCollection AddPostgresOutboxDeadLetters<TStore>(
        this IServiceCollection services,
        StorageTable table
    )
    {
        ArgumentNullException.ThrowIfNull(services);

        _ = PostgresSql.Quote(table);
        MessagingStorageRules.AdmitRegistration<IOutboxDeadLetters<TStore>>(services);
        services.AddKeyedSingleton<IStorageVerification>(
            typeof(TStore),
            PostgresMessagingTables.Outbox(table)
        );
        services.AddScoped<IOutboxDeadLetters<TStore>>(_ => new PostgresOutboxDeadLetters<TStore>(
            table
        ));
        return services;
    }

    /// <summary>Registers a scoped dispatcher for one outbox table and publisher.</summary>
    /// <remarks>
    /// Does not register a global IMessagePublisher or start a worker. A container holds one dispatcher
    /// per store: a second registration for the same store throws rather than dropping its publisher and
    /// routes. An existing <typeparamref name="TPublisher"/> registration is kept. The dispatcher
    /// resolves an <see cref="IOutboxFailurePolicy{TStore}"/>, a logger and a <see cref="TimeProvider"/> when
    /// registered; without one the system provider times the publication deadline.
    /// </remarks>
    /// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
    /// <typeparam name="TPublisher">Consumer publisher interpreting routing keys and defining transport
    /// acceptance.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="table">The outbox table.</param>
    /// <param name="options">The lease, default retry delay and optional route selection.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes, or the route
    /// selection is empty or holds a key that <see cref="MessagingStorageRules.AdmitKey"/>
    /// refuses.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The lease is not positive or the retry delay
    /// is negative.</exception>
    /// <exception cref="InvalidOperationException">A dispatcher is already registered for
    /// <typeparamref name="TStore"/>.</exception>
    public static IServiceCollection AddPostgresOutboxDispatcher<TStore, TPublisher>(
        this IServiceCollection services,
        StorageTable table,
        OutboxDispatchOptions options
    )
        where TPublisher : class, IMessagePublisher
    {
        ArgumentNullException.ThrowIfNull(services);

        _ = PostgresSql.Quote(table);
        options = MessagingStorageRules.AdmitDispatchOptions(options);
        MessagingStorageRules.AdmitRegistration<IOutboxDispatcher<TStore>>(services);
        services.AddKeyedSingleton<IStorageVerification>(
            typeof(TStore),
            PostgresMessagingTables.Outbox(table)
        );

        services.TryAddScoped<TPublisher>();
        services.AddScoped<IOutboxDispatcher<TStore>>(
            provider => new PostgresOutboxDispatcher<TStore>(
                table,
                provider.GetRequiredService<TPublisher>(),
                options,
                provider.GetService<IOutboxFailurePolicy<TStore>>(),
                provider.GetService<ILogger<PostgresOutboxDispatcher<TStore>>>(),
                provider.GetService<TimeProvider>()
            )
        );
        return services;
    }
}
