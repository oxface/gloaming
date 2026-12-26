using Gloaming.Json;
using Gloaming.StorageVerification.StorageAuthoring;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.SqlServer;

/// <summary>Optional registration of the SQL Server inbox roles under a store key.</summary>
/// <remarks>Each method binds an object that can also be constructed directly to its role under
/// <c>TStore</c>, and records its table there for <c>VerifyGloamingStorageAsync</c>; none starts a
/// worker or creates a table.</remarks>
public static class SqlServerInboxServiceCollectionExtensions
{
    /// <summary>Registers scoped intake into one inbox table.</summary>
    /// <remarks>Requires no handler, outbox, publisher or worker.</remarks>
    /// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="table">The inbox table.</param>
    /// <param name="maxPayloadBytes">The most UTF-8 bytes of JSON text a payload can have.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentException">A name is longer than 128 characters.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxPayloadBytes"/> is not
    /// positive.</exception>
    /// <exception cref="InvalidOperationException">An inbox is already registered for
    /// <typeparamref name="TStore"/>.</exception>
    public static IServiceCollection AddSqlServerInbox<TStore>(
        this IServiceCollection services,
        StorageTable table,
        int maxPayloadBytes = JsonAdmission.DefaultMaxBytes
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPayloadBytes);

        _ = SqlServerSql.Quote(table);
        MessagingStorageRules.AdmitRegistration<IInbox<TStore>>(services);
        services.AddKeyedSingleton<IStorageVerification>(
            typeof(TStore),
            SqlServerMessagingTables.Inbox(table)
        );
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
    /// <exception cref="ArgumentException">A name is longer than 128 characters.</exception>
    /// <exception cref="InvalidOperationException">A dead-letter reader is already registered for
    /// <typeparamref name="TStore"/>.</exception>
    public static IServiceCollection AddSqlServerInboxDeadLetters<TStore>(
        this IServiceCollection services,
        StorageTable table
    )
    {
        ArgumentNullException.ThrowIfNull(services);

        _ = SqlServerSql.Quote(table);
        MessagingStorageRules.AdmitRegistration<IInboxDeadLetters<TStore>>(services);
        services.AddKeyedSingleton<IStorageVerification>(
            typeof(TStore),
            SqlServerMessagingTables.Inbox(table)
        );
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
    /// <exception cref="ArgumentException">A name is longer than 128 characters.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="retryDelay"/> is
    /// negative.</exception>
    /// <exception cref="InvalidOperationException">A processor is already registered for
    /// <typeparamref name="TStore"/>.</exception>
    public static IServiceCollection AddSqlServerInboxProcessor<TStore>(
        this IServiceCollection services,
        StorageTable table,
        TimeSpan retryDelay
    )
    {
        ArgumentNullException.ThrowIfNull(services);

        _ = SqlServerSql.Quote(table);
        ArgumentOutOfRangeException.ThrowIfLessThan(retryDelay, TimeSpan.Zero);
        MessagingStorageRules.AdmitRegistration<IInboxProcessor<TStore>>(services);
        services.AddKeyedSingleton<IStorageVerification>(
            typeof(TStore),
            SqlServerMessagingTables.Inbox(table)
        );

        services.AddScoped<IInboxProcessor<TStore>>(provider => new SqlServerInboxProcessor<TStore>(
            table,
            retryDelay,
            provider.GetService<IInboxFailurePolicy<TStore>>(),
            provider.GetService<ILogger<SqlServerInboxProcessor<TStore>>>()
        ));
        return services;
    }
}
