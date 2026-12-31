using Gloaming.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.SqlServer;

/// <summary>Optional registration of the SQL Server inbox roles under a store key.</summary>
/// <remarks>Each method binds an object that can also be constructed directly to its role under
/// <c>TStore</c>, and records its table there for <c>VerifyGloamingStorageAsync</c>; none starts a
/// worker or creates a table. The methods for one <c>TStore</c> name one table.</remarks>
public static class SqlServerInboxServiceCollectionExtensions
{
    /// <summary>Registers scoped intake into one inbox table.</summary>
    /// <remarks>Requires no handler, outbox, publisher or worker.</remarks>
    /// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="table">The inbox table.</param>
    /// <param name="maxPayloadBytes">The most UTF-8 bytes of JSON text a payload can have.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentException">A name is longer than 128 UTF-16 code units.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxPayloadBytes"/> is not
    /// positive.</exception>
    /// <exception cref="InvalidOperationException">An inbox is already registered for
    /// <typeparamref name="TStore"/>, or another inbox role of the store is
    /// registered with a different table.</exception>
    public static IServiceCollection AddSqlServerInbox<TStore>(
        this IServiceCollection services,
        StorageTable table,
        int maxPayloadBytes = JsonAdmission.DefaultMaxBytes
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPayloadBytes);

        MessagingStorageRules.AdmitRegistration<IInbox<TStore>>(services);

        SqlServerMessagingTables.AddInbox<TStore>(services, table);
        services.AddScoped<IInbox<TStore>>(_ => new SqlServerInbox<TStore>(table, maxPayloadBytes));
        return services;
    }

    /// <summary>Registers scoped dead-letter inspection and conditional redrive for one inbox
    /// table.</summary>
    /// <remarks>Authorize each invocation in consumer code.</remarks>
    /// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="table">The inbox table.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentException">A name is longer than 128 UTF-16 code units.</exception>
    /// <exception cref="InvalidOperationException">A dead-letter reader is already registered for
    /// <typeparamref name="TStore"/>, or another inbox role of the store is
    /// registered with a different table.</exception>
    public static IServiceCollection AddSqlServerInboxDeadLetters<TStore>(
        this IServiceCollection services,
        StorageTable table
    )
    {
        ArgumentNullException.ThrowIfNull(services);

        MessagingStorageRules.AdmitRegistration<IInboxDeadLetters<TStore>>(services);

        SqlServerMessagingTables.AddInbox<TStore>(services, table);
        services.AddScoped<IInboxDeadLetters<TStore>>(_ => new SqlServerInboxDeadLetters<TStore>(
            table
        ));
        return services;
    }

    /// <summary>Registers scoped processing for one inbox table; the caller passes each step its
    /// subscription's handler.</summary>
    /// <remarks>
    /// Each step runs in the caller's ReadCommitted transaction. Does not start a worker or create
    /// tables. The processor resolves one <see cref="IInboxFailurePolicy{TStore}"/> for every
    /// subscription and a logger when registered. A container holds one processor per store: a second
    /// registration for the same store throws rather than dropping its options.
    /// </remarks>
    /// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="table">The inbox table.</param>
    /// <param name="retryDelay">Nonnegative delay before a failed delivery is eligible again when
    /// no failure policy is registered; zero makes it eligible at once. Other eligible work may
    /// proceed while the delivery waits.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentException">A name is longer than 128 UTF-16 code units.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="retryDelay"/> is
    /// negative.</exception>
    /// <exception cref="InvalidOperationException">A processor is already registered for
    /// <typeparamref name="TStore"/>, or another inbox role of the store is
    /// registered with a different table.</exception>
    public static IServiceCollection AddSqlServerInboxProcessor<TStore>(
        this IServiceCollection services,
        StorageTable table,
        TimeSpan retryDelay
    )
    {
        ArgumentNullException.ThrowIfNull(services);

        // Constructing the object checks the arguments; it holds no connection or scoped state.
        _ = new SqlServerInboxProcessor<TStore>(table, retryDelay);
        MessagingStorageRules.AdmitRegistration<IInboxProcessor<TStore>>(services);

        SqlServerMessagingTables.AddInbox<TStore>(services, table);

        services.AddScoped<IInboxProcessor<TStore>>(provider => new SqlServerInboxProcessor<TStore>(
            table,
            retryDelay,
            provider.GetService<IInboxFailurePolicy<TStore>>(),
            provider.GetService<ILogger<SqlServerInboxProcessor<TStore>>>()
        ));
        return services;
    }

    /// <summary>Registers scoped backlog reads of one inbox table.</summary>
    /// <remarks>Registers no health check and no gauge: the application calls the read from its own.</remarks>
    /// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="table">The inbox table.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentException">A name is longer than 128 UTF-16 code units.</exception>
    /// <exception cref="InvalidOperationException">A backlog read is already registered for
    /// <typeparamref name="TStore"/>, or another inbox role of the store is
    /// registered with a different table.</exception>
    public static IServiceCollection AddSqlServerInboxBacklog<TStore>(
        this IServiceCollection services,
        StorageTable table
    )
    {
        ArgumentNullException.ThrowIfNull(services);

        MessagingStorageRules.AdmitRegistration<IInboxBacklog<TStore>>(services);

        SqlServerMessagingTables.AddInbox<TStore>(services, table);
        services.AddScoped<IInboxBacklog<TStore>>(_ => new SqlServerInboxBacklog<TStore>(table));
        return services;
    }

    /// <summary>Registers scoped retention of one inbox table.</summary>
    /// <remarks>Registers no worker: rows are deleted only when the application calls it. Authorize each
    /// invocation in consumer code.</remarks>
    /// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="table">The inbox table.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentException">A name is longer than 128 UTF-16 code units.</exception>
    /// <exception cref="InvalidOperationException">Retention is already registered for
    /// <typeparamref name="TStore"/>, or another inbox role of the store is
    /// registered with a different table.</exception>
    public static IServiceCollection AddSqlServerInboxRetention<TStore>(
        this IServiceCollection services,
        StorageTable table
    )
    {
        ArgumentNullException.ThrowIfNull(services);

        MessagingStorageRules.AdmitRegistration<IInboxRetention<TStore>>(services);

        SqlServerMessagingTables.AddInbox<TStore>(services, table);
        services.AddScoped<IInboxRetention<TStore>>(_ => new SqlServerInboxRetention<TStore>(
            table
        ));
        return services;
    }
}
