using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>Independent scoped writing and maintenance roles, using consumer-typed contexts.</summary>
public static class EventStoreServiceCollectionExtensions
{
    /// <summary>Registers a typed consumer store for ordinary writes only; register maintenance with <see cref="AddAggregateRebuilder{TAggregate, TRebuilder}"/>.</summary>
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

    /// <summary>Registers the consumer full-replay rebuilder as a separately selected maintenance dependency.</summary>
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
