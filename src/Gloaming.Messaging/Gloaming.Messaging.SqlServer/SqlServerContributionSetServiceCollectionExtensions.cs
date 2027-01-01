using Gloaming.Json;
using Gloaming.StorageVerification.StorageAuthoring;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.SqlServer;

/// <summary>Optional registration of SQL Server contribution sets under a store key.</summary>
/// <remarks>The method binds an object that can also be constructed directly to its contract under
/// <c>TStore</c>, and records the tables it takes there for <c>VerifyGloamingStorageAsync</c>; it
/// starts no worker, reads no clock and creates no table.</remarks>
public static class SqlServerContributionSetServiceCollectionExtensions
{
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
    /// <exception cref="ArgumentException">A name is longer than 128 UTF-16 code units, or both tables are
    /// the same.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxPayloadBytes"/> or
    /// <paramref name="maxExpected"/> is not positive.</exception>
    /// <exception cref="InvalidOperationException">Contribution sets are already registered for
    /// <typeparamref name="TStore"/>.</exception>
    public static IServiceCollection AddSqlServerContributionSets<TStore>(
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

        MessagingStorageRules.AdmitRegistration<IContributionSets<TStore>>(services);

        foreach (var verification in SqlServerMessagingTables.ContributionPair(sets, contributions))
            services.AddKeyedSingleton<IStorageVerification>(typeof(TStore), verification);

        return services.AddScoped<IContributionSets<TStore>>(
            provider => new SqlServerContributionSets<TStore>(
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
