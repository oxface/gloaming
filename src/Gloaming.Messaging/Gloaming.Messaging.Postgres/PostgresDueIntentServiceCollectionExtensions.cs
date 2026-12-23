using Gloaming.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.Postgres;

/// <summary>Optional registration of PostgreSQL due intents and contribution sets under a store
/// key.</summary>
/// <remarks>Each method only binds an object that can also be constructed directly to its contract
/// under <c>TStore</c>; none starts a worker, reads a clock or creates a table.</remarks>
public static class PostgresDueIntentServiceCollectionExtensions
{
    /// <summary>Registers scoped due intents in one table, released into one outbox
    /// table.</summary>
    /// <typeparam name="TStore">The key naming the module's registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="table">The due-intent table.</param>
    /// <param name="outbox">The module's outbox table in the same database.</param>
    /// <param name="maximumPayloadBytes">The most UTF-8 bytes of JSON text a staged payload can
    /// have.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maximumPayloadBytes"/> is not
    /// positive.</exception>
    /// <exception cref="InvalidOperationException">Due intents are already registered for
    /// <typeparamref name="TStore"/>.</exception>
    public static IServiceCollection AddPostgresDueIntents<TStore>(
        this IServiceCollection services,
        StorageTable table,
        StorageTable outbox,
        int maximumPayloadBytes = JsonAdmission.DefaultMaximumBytes
    )
    {
        ArgumentNullException.ThrowIfNull(services);

        // Constructing the object checks the arguments; it holds no connection or scoped state.
        _ = new PostgresDueIntents<TStore>(table, outbox, maximumPayloadBytes);
        RefuseDuplicate<IDueIntents<TStore>>(services, "Due intents are");
        return services.AddScoped<IDueIntents<TStore>>(_ => new PostgresDueIntents<TStore>(
            table,
            outbox,
            maximumPayloadBytes
        ));
    }

    /// <summary>Registers scoped contribution sets in one pair of tables.</summary>
    /// <remarks>Resolving them requires an <see cref="IOutbox{TStore}"/> and an
    /// <see cref="IDueIntents{TStore}"/> registered under the same key.</remarks>
    /// <typeparam name="TStore">The key naming the module's registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="sets">The set table.</param>
    /// <param name="contributions">The contribution table.</param>
    /// <param name="maximumPayloadBytes">The most UTF-8 bytes of JSON text a contribution or a
    /// retained notice can have.</param>
    /// <param name="maximumExpected">The most contributors a registered set can expect.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maximumPayloadBytes"/> or
    /// <paramref name="maximumExpected"/> is not positive.</exception>
    /// <exception cref="InvalidOperationException">Contribution sets are already registered for
    /// <typeparamref name="TStore"/>.</exception>
    public static IServiceCollection AddPostgresContributionSets<TStore>(
        this IServiceCollection services,
        StorageTable sets,
        StorageTable contributions,
        int maximumPayloadBytes = JsonAdmission.DefaultMaximumBytes,
        int maximumExpected = 100
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumPayloadBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumExpected);

        _ = PostgresSql.QuotePair(sets, contributions);
        RefuseDuplicate<IContributionSets<TStore>>(services, "Contribution sets are");
        return services.AddScoped<IContributionSets<TStore>>(
            provider => new PostgresContributionSets<TStore>(
                sets,
                contributions,
                provider.GetRequiredService<IOutbox<TStore>>(),
                provider.GetRequiredService<IDueIntents<TStore>>(),
                maximumPayloadBytes,
                maximumExpected
            )
        );
    }

    private static void RefuseDuplicate<TService>(IServiceCollection services, string subject)
    {
        if (services.Any(item => item.ServiceType == typeof(TService) && !item.IsKeyedService))
            throw new InvalidOperationException($"{subject} already registered for this store.");
    }
}
