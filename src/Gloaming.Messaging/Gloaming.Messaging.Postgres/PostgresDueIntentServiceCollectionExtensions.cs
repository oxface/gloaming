using Gloaming.Json;
using Gloaming.StorageVerification.StorageAuthoring;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.Postgres;

/// <summary>Optional registration of PostgreSQL due intents and contribution sets under a store
/// key.</summary>
/// <remarks>Each method binds an object that can also be constructed directly to its contract under
/// <c>TStore</c>, and records the tables it takes there for <c>VerifyGloamingStorageAsync</c>; none
/// starts a worker, reads a clock or creates a table.</remarks>
public static class PostgresDueIntentServiceCollectionExtensions
{
    /// <summary>Registers scoped due intents in one table, released into one outbox
    /// table.</summary>
    /// <typeparam name="TStore">The key naming the module's registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="table">The due-intent table.</param>
    /// <param name="outbox">The module's outbox table in the same database.</param>
    /// <param name="maxPayloadBytes">The most UTF-8 bytes of JSON text a staged payload can
    /// have.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxPayloadBytes"/> is not
    /// positive.</exception>
    /// <exception cref="InvalidOperationException">Due intents are already registered for
    /// <typeparamref name="TStore"/>.</exception>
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
        services.AddKeyedSingleton<IStorageVerification>(
            typeof(TStore),
            PostgresMessagingTables.DueIntent(table)
        );
        services.AddKeyedSingleton<IStorageVerification>(
            typeof(TStore),
            PostgresMessagingTables.Outbox(outbox)
        );
        return services.AddScoped<IDueIntents<TStore>>(_ => new PostgresDueIntents<TStore>(
            table,
            outbox,
            maxPayloadBytes
        ));
    }

    /// <summary>Registers scoped contribution sets in one pair of tables.</summary>
    /// <remarks>Resolving them requires an <see cref="IOutbox{TStore}"/> and an
    /// <see cref="IDueIntents{TStore}"/> registered under the same key.</remarks>
    /// <typeparam name="TStore">The key naming the module's registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="sets">The set table.</param>
    /// <param name="contributions">The contribution table.</param>
    /// <param name="maxPayloadBytes">The most UTF-8 bytes of JSON text a contribution or a
    /// stored notice can have.</param>
    /// <param name="maxExpected">The most contributors a registered set can expect.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes, or both tables are
    /// the same.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxPayloadBytes"/> or
    /// <paramref name="maxExpected"/> is not positive.</exception>
    /// <exception cref="InvalidOperationException">Contribution sets are already registered for
    /// <typeparamref name="TStore"/>.</exception>
    public static IServiceCollection AddPostgresContributionSets<TStore>(
        this IServiceCollection services,
        StorageTable sets,
        StorageTable contributions,
        int maxPayloadBytes = JsonAdmission.DefaultMaxBytes,
        int maxExpected = 100
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPayloadBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxExpected);

        _ = PostgresSql.QuotePair(sets, contributions);
        MessagingStorageRules.AdmitRegistration<IContributionSets<TStore>>(services);

        foreach (var verification in PostgresMessagingTables.ContributionPair(sets, contributions))
            services.AddKeyedSingleton<IStorageVerification>(typeof(TStore), verification);

        return services.AddScoped<IContributionSets<TStore>>(
            provider => new PostgresContributionSets<TStore>(
                sets,
                contributions,
                provider.GetRequiredService<IOutbox<TStore>>(),
                provider.GetRequiredService<IDueIntents<TStore>>(),
                maxPayloadBytes,
                maxExpected
            )
        );
    }
}
