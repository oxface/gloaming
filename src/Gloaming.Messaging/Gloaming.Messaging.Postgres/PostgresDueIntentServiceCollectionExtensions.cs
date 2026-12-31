using Gloaming.Json;
using Gloaming.StorageVerification.StorageAuthoring;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.Postgres;

/// <summary>Optional registration of PostgreSQL due intents under a store key.</summary>
/// <remarks>The method binds an object that can also be constructed directly to its contract under
/// <c>TStore</c>, and records the tables it takes there for <c>VerifyGloamingStorageAsync</c>; it
/// starts no worker, reads no clock and creates no table.</remarks>
public static class PostgresDueIntentServiceCollectionExtensions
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
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxPayloadBytes"/> is not
    /// positive.</exception>
    /// <exception cref="InvalidOperationException">Due intents are already registered for
    /// <typeparamref name="TStore"/>, or an outbox role of the store is registered with a different
    /// table than <paramref name="outbox"/>.</exception>
    public static IServiceCollection AddPostgresDueIntents<TStore>(
        this IServiceCollection services,
        StorageTable table,
        StorageTable outbox,
        int maxPayloadBytes = JsonAdmission.DefaultMaxBytes
    )
    {
        ArgumentNullException.ThrowIfNull(services);

        // Constructing the object checks the arguments; it holds no connection or scoped state.
        _ = new PostgresDueIntents<TStore>(table, outbox, maxPayloadBytes);
        MessagingStorageRules.AdmitRegistration<IDueIntents<TStore>>(services);

        // First, because it refuses another outbox table than the store's, and a refused call adds
        // nothing.
        PostgresMessagingTables.AddOutbox<TStore>(services, outbox);
        services.AddKeyedSingleton<IStorageVerification>(
            typeof(TStore),
            PostgresMessagingTables.DueIntent(table)
        );
        return services.AddScoped<IDueIntents<TStore>>(_ => new PostgresDueIntents<TStore>(
            table,
            outbox,
            maxPayloadBytes
        ));
    }
}
