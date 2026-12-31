using Gloaming.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.SqlServer;

/// <summary>Optional registration of the SQL Server outbox roles under a store key.</summary>
/// <remarks>Each method binds an object that can also be constructed directly to its role under
/// <c>TStore</c>, and records its table there for <c>VerifyGloamingStorageAsync</c>; none starts a
/// worker or creates a table. The methods for one <c>TStore</c> name one table.</remarks>
public static class SqlServerOutboxServiceCollectionExtensions
{
    /// <summary>Registers scoped enqueue into one outbox table.</summary>
    /// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="table">The outbox table.</param>
    /// <param name="maxPayloadBytes">The most UTF-8 bytes of JSON text a payload can have.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentException">A name is longer than 128 UTF-16 code units.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxPayloadBytes"/> is not
    /// positive.</exception>
    /// <exception cref="InvalidOperationException">An outbox is already registered for
    /// <typeparamref name="TStore"/>, or another outbox role of the store is
    /// registered with a different table.</exception>
    public static IServiceCollection AddSqlServerOutbox<TStore>(
        this IServiceCollection services,
        StorageTable table,
        int maxPayloadBytes = JsonAdmission.DefaultMaxBytes
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPayloadBytes);

        MessagingStorageRules.AdmitRegistration<IOutbox<TStore>>(services);

        SqlServerMessagingTables.AddOutbox<TStore>(services, table);
        services.AddScoped<IOutbox<TStore>>(_ => new SqlServerOutbox<TStore>(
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
    /// <exception cref="ArgumentException">A name is longer than 128 UTF-16 code units.</exception>
    /// <exception cref="InvalidOperationException">A dead-letter reader is already registered for
    /// <typeparamref name="TStore"/>, or another outbox role of the store is
    /// registered with a different table.</exception>
    public static IServiceCollection AddSqlServerOutboxDeadLetters<TStore>(
        this IServiceCollection services,
        StorageTable table
    )
    {
        ArgumentNullException.ThrowIfNull(services);

        MessagingStorageRules.AdmitRegistration<IOutboxDeadLetters<TStore>>(services);

        SqlServerMessagingTables.AddOutbox<TStore>(services, table);
        services.AddScoped<IOutboxDeadLetters<TStore>>(_ => new SqlServerOutboxDeadLetters<TStore>(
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
    /// <param name="options">The lease, the default retry delay and the routes to claim.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentException">A name is longer than 128 UTF-16 code units, or the
    /// options name more than 2,082 routes.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The lease is not positive or is longer than
    /// <see cref="MessagingStorageRules.MaxLeaseDuration"/>, or the retry delay is
    /// negative.</exception>
    /// <exception cref="InvalidOperationException">A dispatcher is already registered for
    /// <typeparamref name="TStore"/>, or another outbox role of the store is
    /// registered with a different table.</exception>
    public static IServiceCollection AddSqlServerOutboxDispatcher<TStore, TPublisher>(
        this IServiceCollection services,
        StorageTable table,
        OutboxDispatchOptions options
    )
        where TPublisher : class, IMessagePublisher
    {
        ArgumentNullException.ThrowIfNull(services);

        MessagingStorageRules.AdmitDispatchOptions(options);
        SqlServerOutboxDispatcher<TStore>.AdmitRoutes(options);
        MessagingStorageRules.AdmitRegistration<IOutboxDispatcher<TStore>>(services);

        SqlServerMessagingTables.AddOutbox<TStore>(services, table);

        services.TryAddScoped<TPublisher>();
        services.AddScoped<IOutboxDispatcher<TStore>>(
            provider => new SqlServerOutboxDispatcher<TStore>(
                table,
                provider.GetRequiredService<TPublisher>(),
                options,
                provider.GetService<IOutboxFailurePolicy<TStore>>(),
                provider.GetService<ILogger<SqlServerOutboxDispatcher<TStore>>>(),
                provider.GetService<TimeProvider>()
            )
        );
        return services;
    }

    /// <summary>Registers scoped backlog reads of one outbox table.</summary>
    /// <remarks>Registers no health check and no gauge: the application calls the read from its own.</remarks>
    /// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="table">The outbox table.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentException">A name is longer than 128 UTF-16 code units.</exception>
    /// <exception cref="InvalidOperationException">A backlog read is already registered for
    /// <typeparamref name="TStore"/>, or another outbox role of the store is
    /// registered with a different table.</exception>
    public static IServiceCollection AddSqlServerOutboxBacklog<TStore>(
        this IServiceCollection services,
        StorageTable table
    )
    {
        ArgumentNullException.ThrowIfNull(services);

        MessagingStorageRules.AdmitRegistration<IOutboxBacklog<TStore>>(services);

        SqlServerMessagingTables.AddOutbox<TStore>(services, table);
        services.AddScoped<IOutboxBacklog<TStore>>(_ => new SqlServerOutboxBacklog<TStore>(table));
        return services;
    }

    /// <summary>Registers scoped retention of one outbox table.</summary>
    /// <remarks>Registers no worker: rows are deleted only when the application calls it. Authorize each
    /// invocation in consumer code.</remarks>
    /// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="table">The outbox table.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentException">A name is longer than 128 UTF-16 code units.</exception>
    /// <exception cref="InvalidOperationException">Retention is already registered for
    /// <typeparamref name="TStore"/>, or another outbox role of the store is
    /// registered with a different table.</exception>
    public static IServiceCollection AddSqlServerOutboxRetention<TStore>(
        this IServiceCollection services,
        StorageTable table
    )
    {
        ArgumentNullException.ThrowIfNull(services);

        MessagingStorageRules.AdmitRegistration<IOutboxRetention<TStore>>(services);

        SqlServerMessagingTables.AddOutbox<TStore>(services, table);
        services.AddScoped<IOutboxRetention<TStore>>(_ => new SqlServerOutboxRetention<TStore>(
            table
        ));
        return services;
    }
}
