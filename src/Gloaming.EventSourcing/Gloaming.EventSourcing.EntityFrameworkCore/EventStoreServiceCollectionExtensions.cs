using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>Registers a consumer's event store and aggregate rebuilder as scoped
/// services.</summary>
public static class EventStoreServiceCollectionExtensions
{
    /// <summary>Registers a consumer's store as the <see cref="IEventStore{TAggregate}"/> of an
    /// aggregate.</summary>
    /// <remarks>It registers <typeparamref name="TStore"/> as scoped unless it is already
    /// registered, and <see cref="TimeProvider.System"/> unless a <see cref="TimeProvider"/> is. It
    /// registers no rebuilder: see
    /// <see cref="AddAggregateRebuilder{TAggregate, TRebuilder}"/>.</remarks>
    /// <typeparam name="TAggregate">The aggregate.</typeparam>
    /// <typeparam name="TStore">The store.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection, for chaining.</returns>
    /// <exception cref="InvalidOperationException">A store is already registered for
    /// <typeparamref name="TAggregate"/>.</exception>
    public static IServiceCollection AddEventStore<TAggregate, TStore>(
        this IServiceCollection services
    )
        where TAggregate : class
        where TStore : class, IEventStore<TAggregate>
    {
        ArgumentNullException.ThrowIfNull(services);
        AdmitRegistration<IEventStore<TAggregate>>(services);

        services.TryAddScoped<TStore>();
        services.AddScoped<IEventStore<TAggregate>>(provider =>
            provider.GetRequiredService<TStore>()
        );
        services.TryAddSingleton(TimeProvider.System);
        return services;
    }

    /// <summary>Registers a consumer's rebuilder as the
    /// <see cref="IAggregateRebuilder{TAggregate}"/> of an aggregate.</summary>
    /// <remarks>It registers <typeparamref name="TRebuilder"/> as scoped unless it is already
    /// registered.</remarks>
    /// <typeparam name="TAggregate">The aggregate.</typeparam>
    /// <typeparam name="TRebuilder">The rebuilder.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection, for chaining.</returns>
    /// <exception cref="InvalidOperationException">A rebuilder is already registered for
    /// <typeparamref name="TAggregate"/>.</exception>
    public static IServiceCollection AddAggregateRebuilder<TAggregate, TRebuilder>(
        this IServiceCollection services
    )
        where TAggregate : class
        where TRebuilder : class, IAggregateRebuilder<TAggregate>
    {
        ArgumentNullException.ThrowIfNull(services);
        AdmitRegistration<IAggregateRebuilder<TAggregate>>(services);

        services.TryAddScoped<TRebuilder>();
        services.AddScoped<IAggregateRebuilder<TAggregate>>(provider =>
            provider.GetRequiredService<TRebuilder>()
        );
        return services;
    }

    // A dropped second call would hide another implementation.
    private static void AdmitRegistration<TService>(IServiceCollection services)
    {
        if (services.Any(item => item.ServiceType == typeof(TService) && !item.IsKeyedService))
            throw new InvalidOperationException(
                $"{typeof(TService)} is already registered; register it once."
            );
    }
}
