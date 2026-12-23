using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres;

/// <summary>Optional registration of the recurrence operations under a store key.</summary>
public static class PostgresRecurrenceServiceCollectionExtensions
{
    /// <summary>Registers scoped <see cref="PostgresRecurringIntents{TStore}"/> over one generation
    /// table.</summary>
    /// <remarks>Resolving them requires an <see cref="IDueIntents{TStore}"/> registered under the
    /// same key. No clock, worker or migration is installed.</remarks>
    /// <typeparam name="TStore">The key naming the module's registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="table">The generation table.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes.</exception>
    /// <exception cref="InvalidOperationException">Recurrence is already registered for
    /// <typeparamref name="TStore"/>.</exception>
    public static IServiceCollection AddPostgresRecurrence<TStore>(
        this IServiceCollection services,
        StorageTable table
    )
    {
        ArgumentNullException.ThrowIfNull(services);

        _ = RecurrenceStorage.Quote(table);
        if (services.Any(item => item.ServiceType == typeof(PostgresRecurringIntents<TStore>)))
            throw new InvalidOperationException("Recurrence is already registered for this store.");

        return services.AddScoped(provider => new PostgresRecurringIntents<TStore>(
            table,
            provider.GetRequiredService<IDueIntents<TStore>>()
        ));
    }
}
