using Gloaming.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.SqlServer;

/// <summary>Optional registration of the SQL Server inbox roles under a store key.</summary>
/// <remarks>Each method only binds an object that can also be constructed directly to its role under
/// <c>TStore</c>; none starts a worker or creates a table.</remarks>
public static class SqlServerInboxServiceCollectionExtensions
{
    /// <summary>Registers scoped retained intake into one inbox table. Requires no handler, outbox,
    /// publisher or worker.</summary>
    /// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="table">The inbox table.</param>
    /// <param name="maximumPayloadBytes">The most UTF-8 bytes of JSON text a payload can have.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maximumPayloadBytes"/> is not
    /// positive.</exception>
    public static IServiceCollection AddSqlServerInbox<TStore>(
        this IServiceCollection services,
        StorageTable table,
        int maximumPayloadBytes = JsonAdmission.DefaultMaximumBytes
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumPayloadBytes);

        _ = SqlServerSql.Quote(table);
        services.TryAddScoped<IInbox<TStore>>(_ => new SqlServerInbox<TStore>(
            table,
            maximumPayloadBytes
        ));
        return services;
    }

    /// <summary>Registers scoped dead-letter inspection and conditional retry for one inbox table.
    /// Authorize each invocation in consumer code.</summary>
    /// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="table">The inbox table.</param>
    /// <returns>The same service collection.</returns>
    public static IServiceCollection AddSqlServerInboxDeadLetters<TStore>(
        this IServiceCollection services,
        StorageTable table
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(table);

        _ = SqlServerSql.Quote(table);
        services.TryAddScoped<IInboxDeadLetters<TStore>>(_ => new SqlServerInboxDeadLetters<TStore>(
            table
        ));
        return services;
    }

    /// <summary>Registers scoped processing for one inbox table; the caller passes each step its
    /// subscription's handler.</summary>
    /// <remarks>
    /// Each step runs in the caller's ReadCommitted transaction. Does not start a worker or create
    /// tables. A subscription's failure policy is the <see cref="IInboxFailurePolicy{TStore}"/> keyed
    /// by its subscription key. The processor resolves it from its scope after a handler or completion
    /// failure and successful rollback to the savepoint, not for an unreadable retained envelope.
    /// A container holds one processor per store: a second registration for the same store throws
    /// rather than dropping its options.
    /// </remarks>
    /// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="table">The inbox table.</param>
    /// <param name="options">The default retry delay.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="InvalidOperationException">A processor is already registered for
    /// <typeparamref name="TStore"/>.</exception>
    public static IServiceCollection AddSqlServerInboxProcessor<TStore>(
        this IServiceCollection services,
        StorageTable table,
        InboxProcessingOptions options
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(options);

        _ = SqlServerSql.Quote(table);
        MessagingStorageRules.AdmitProcessingOptions(options);
        if (
            services.Any(item =>
                item.ServiceType == typeof(IInboxProcessor<TStore>) && !item.IsKeyedService
            )
        )
            throw new InvalidOperationException(
                "An inbox processor is already registered for this store."
            );

        services.AddScoped<IInboxProcessor<TStore>>(provider => new SqlServerInboxProcessor<TStore>(
            table,
            options,
            subscriptionKey =>
                provider.GetKeyedService<IInboxFailurePolicy<TStore>>(subscriptionKey),
            provider.GetService<ILogger<SqlServerInboxProcessor<TStore>>>()
        ));
        return services;
    }
}
