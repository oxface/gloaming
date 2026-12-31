using Gloaming.StorageVerification.StorageAuthoring;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.SqlServer;

/// <summary>Optional registration of SQL Server recurring intents under a store key.</summary>
/// <remarks>The method binds an object that can also be constructed directly, and records its table
/// under <c>TStore</c> for <c>VerifyGloamingStorageAsync</c>; it starts no worker, reads no clock and
/// creates no table.</remarks>
public static class SqlServerRecurringIntentsServiceCollectionExtensions
{
    /// <summary>Registers scoped <see cref="IRecurringIntents{TStore}"/> over one generation
    /// table.</summary>
    /// <remarks>Resolving them requires an <see cref="IDueIntents{TStore}"/> registered under the
    /// same key.</remarks>
    /// <typeparam name="TStore">The key naming the module's registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="table">The generation table.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentException">A name is longer than 128 UTF-16 code units.</exception>
    /// <exception cref="InvalidOperationException">Recurring intents are already registered for
    /// <typeparamref name="TStore"/>.</exception>
    public static IServiceCollection AddSqlServerRecurringIntents<TStore>(
        this IServiceCollection services,
        StorageTable table
    )
    {
        ArgumentNullException.ThrowIfNull(services);

        MessagingStorageRules.AdmitRegistration<IRecurringIntents<TStore>>(services);

        services.AddKeyedSingleton<IStorageVerification>(
            typeof(TStore),
            SqlServerMessagingTables.RecurringIntent(table)
        );

        return services.AddScoped<IRecurringIntents<TStore>>(
            provider => new SqlServerRecurringIntents<TStore>(
                table,
                provider.GetRequiredService<IDueIntents<TStore>>()
            )
        );
    }
}
