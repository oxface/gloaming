using Gloaming.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.SqlServer;

/// <summary>Optional registration of the SQL Server due-intent roles under a store key.</summary>
/// <remarks>Each method binds an object that can also be constructed directly to its contract under
/// <c>TStore</c>, and records the tables it takes there for <c>VerifyGloamingStorageAsync</c>; none
/// starts a worker or creates a table. The methods for one <c>TStore</c> name one due-intent
/// table.</remarks>
public static class SqlServerDueIntentServiceCollectionExtensions
{
    /// <summary>Registers scoped due intents in one table, released into one outbox
    /// table.</summary>
    /// <typeparam name="TStore">The key naming the module's registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="table">The due-intent table.</param>
    /// <param name="outbox">The module's outbox table in the same database, the one that the outbox
    /// roles of <typeparamref name="TStore"/> name.</param>
    /// <param name="maxPayloadBytes">The most UTF-8 bytes of JSON text a staged payload can
    /// have.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentException">A name is longer than 128 UTF-16 code units.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxPayloadBytes"/> is not
    /// positive.</exception>
    /// <exception cref="InvalidOperationException">Due intents are already registered for
    /// <typeparamref name="TStore"/>, or a role of the store is registered with a different due-intent
    /// table than <paramref name="table"/> or a different outbox table than
    /// <paramref name="outbox"/>.</exception>
    public static IServiceCollection AddSqlServerDueIntents<TStore>(
        this IServiceCollection services,
        StorageTable table,
        StorageTable outbox,
        int maxPayloadBytes = JsonAdmission.DefaultMaxBytes
    )
    {
        ArgumentNullException.ThrowIfNull(services);

        // Constructing the object checks the arguments; it holds no connection or scoped state.
        _ = new SqlServerDueIntents<TStore>(table, outbox, maxPayloadBytes);
        MessagingStorageRules.AdmitRegistration<IDueIntents<TStore>>(services);

        SqlServerMessagingTables.AddDueIntents<TStore>(services, table, outbox);
        return services.AddScoped<IDueIntents<TStore>>(_ => new SqlServerDueIntents<TStore>(
            table,
            outbox,
            maxPayloadBytes
        ));
    }

    /// <summary>Registers scoped backlog reads of one due-intent table.</summary>
    /// <remarks>Registers no health check and no gauge: the application calls the read from its own.</remarks>
    /// <typeparam name="TStore">The key naming the module's registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="table">The due-intent table.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentException">A name is longer than 128 UTF-16 code units.</exception>
    /// <exception cref="InvalidOperationException">A backlog read is already registered for
    /// <typeparamref name="TStore"/>, or another due-intent role of the store is
    /// registered with a different table.</exception>
    public static IServiceCollection AddSqlServerDueIntentBacklog<TStore>(
        this IServiceCollection services,
        StorageTable table
    )
    {
        ArgumentNullException.ThrowIfNull(services);

        MessagingStorageRules.AdmitRegistration<IDueIntentBacklog<TStore>>(services);

        SqlServerMessagingTables.AddDueIntents<TStore>(services, table);
        services.AddScoped<IDueIntentBacklog<TStore>>(_ => new SqlServerDueIntentBacklog<TStore>(
            table
        ));
        return services;
    }

    /// <summary>Registers scoped retention of one due-intent table.</summary>
    /// <remarks>Registers no worker: rows are deleted only when the application calls it. Authorize each
    /// invocation in consumer code.</remarks>
    /// <typeparam name="TStore">The key naming the module's registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="table">The due-intent table.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentException">A name is longer than 128 UTF-16 code units.</exception>
    /// <exception cref="InvalidOperationException">Retention is already registered for
    /// <typeparamref name="TStore"/>, or another due-intent role of the store is
    /// registered with a different table.</exception>
    public static IServiceCollection AddSqlServerDueIntentRetention<TStore>(
        this IServiceCollection services,
        StorageTable table
    )
    {
        ArgumentNullException.ThrowIfNull(services);

        MessagingStorageRules.AdmitRegistration<IDueIntentRetention<TStore>>(services);

        SqlServerMessagingTables.AddDueIntents<TStore>(services, table);
        services.AddScoped<IDueIntentRetention<TStore>>(
            _ => new SqlServerDueIntentRetention<TStore>(table)
        );
        return services;
    }
}
