using Gloaming.StorageVerification.StorageAuthoring;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.Sqlite;

/// <summary>Optional registration of SQLite recurrence under a store key.</summary>
/// <remarks>The method binds an object that can also be constructed directly, and records its table
/// under <c>TStore</c> for <c>VerifyGloamingStorageAsync</c>; it starts no worker, reads no clock and
/// creates no table.</remarks>
public static class SqliteRecurrenceServiceCollectionExtensions
{
    /// <summary>Registers scoped <see cref="SqliteRecurringIntents{TStore}"/> over one generation
    /// table.</summary>
    /// <remarks>Resolving them requires an <see cref="IDueIntents{TStore}"/> registered under the
    /// same key.</remarks>
    /// <typeparam name="TStore">The key naming the module's registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="table">The generation table.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="InvalidOperationException">Recurrence is already registered for
    /// <typeparamref name="TStore"/>.</exception>
    public static IServiceCollection AddSqliteRecurrence<TStore>(
        this IServiceCollection services,
        StorageTable table
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(table);

        _ = SqliteSql.Quote(table);
        MessagingStorageRules.AdmitRegistration<SqliteRecurringIntents<TStore>>(services);
        services.AddKeyedSingleton<IStorageVerification>(
            typeof(TStore),
            SqliteMessagingTables.RecurringIntent(table)
        );

        return services.AddScoped(provider => new SqliteRecurringIntents<TStore>(
            table,
            provider.GetRequiredService<IDueIntents<TStore>>()
        ));
    }
}
