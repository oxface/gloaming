using Gloaming.ActorIdentity;
using Gloaming.Auditing.EntityFrameworkCore;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Hosting;
using Gloaming.Messaging.Postgres;
using Gloaming.Samples.Wholesale.Access.Contracts;
using Gloaming.Samples.Wholesale.Inventory.Contracts;
using Gloaming.Samples.Wholesale.Inventory.Messaging;
using Gloaming.Samples.Wholesale.Inventory.StockPositions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Gloaming.Samples.Wholesale.Inventory;

public static class InventoryRegistration
{
    /// <summary>Exposes durable in-process receipt; compose with reservation inbox registration.</summary>
    /// <remarks>The host registers the deployment's <see cref="AdmittedOrganizations"/>.</remarks>
    public static IServiceCollection AddStockReservationIntake(this IServiceCollection services) =>
        services.AddSingleton<IStockReservationIntake, Reservations.StockReservationIntake>();

    /// <summary>Registers reservation intake/processing; compose with stock commands and consumer transport.</summary>
    /// <remarks>The host registers the deployment's <see cref="AdmittedOrganizations"/>.</remarks>
    public static IServiceCollection AddStockReservationInbox(this IServiceCollection services)
    {
        services.TryAddScoped<ActorContextAccessor>();
        services.TryAddScoped<IActorContextAccessor>(provider =>
            provider.GetRequiredService<ActorContextAccessor>()
        );
        services.TryAddScoped<IActorContextInitializer>(provider =>
            provider.GetRequiredService<ActorContextAccessor>()
        );
        services.AddPostgresInbox<InventoryDbContext>(InventoryDbContext.Inbox);
        RegisterInboxProcessor(services);
        return services.AddInboxHandler<InventoryDbContext, Reservations.StockReservationHandler>(
            StockReservationAdmission.Subscription
        );
    }

    public static IServiceCollection AddInventoryQueries(this IServiceCollection services) =>
        services.AddScoped<IStockCatalog, StockCatalog>();

    public static IServiceCollection AddStockPositionHistory(this IServiceCollection services) =>
        RegisterHistory(services);

    private static IServiceCollection RegisterHistory(IServiceCollection services)
    {
        services.TryAddScoped<StockPositionHistoryReader>();
        services.TryAddScoped<IStockPositionHistory>(provider =>
            provider.GetRequiredService<StockPositionHistoryReader>()
        );
        return services;
    }

    private static void RegisterStore(IServiceCollection services)
    {
        services.AddEventStore<StockPositionAggregate, StockPositionStore>();
    }

    public static IServiceCollection AddStockPositionRebuilding(this IServiceCollection services)
    {
        RegisterHistory(services);
        services.AddAggregateRebuilder<StockPositionAggregate, StockPositionRebuilder>();
        return services.AddScoped<IStockPositionRebuilding, StockPositionRebuilding>();
    }

    public static IServiceCollection AddStockPositionCommands(this IServiceCollection services)
    {
        services.AddPostgresOutbox<InventoryDbContext>(InventoryDbContext.Outbox);
        services.TryAddScoped<InventoryMessageContext>();
        services.TryAddScoped<StockIssueMessages>();
        RegisterStore(services);
        services.TryAddScoped(provider => new InlineStateReader<EventStream, StockPositionStateRow>(
            provider.GetRequiredService<InventoryDbContext>()
        ));
        return services.AddScoped<IStockPositionCommands, StockPositionCommands>();
    }

    /// <summary>Registers stock-issue command processing; compose with stock commands and consumer transport.</summary>
    /// <remarks>The host registers the deployment's <see cref="AdmittedOrganizations"/>.</remarks>
    public static IServiceCollection AddStockIssueInbox(this IServiceCollection services)
    {
        services.TryAddScoped<ActorContextAccessor>();
        services.TryAddScoped<IActorContextAccessor>(provider =>
            provider.GetRequiredService<ActorContextAccessor>()
        );
        services.TryAddScoped<IActorContextInitializer>(provider =>
            provider.GetRequiredService<ActorContextAccessor>()
        );
        services.AddScoped<IAudit<InventoryDbContext>, EfAudit<InventoryDbContext>>();
        services.AddScoped<InventoryAudit>();
        services.AddPostgresInbox<InventoryDbContext>(InventoryDbContext.Inbox);
        RegisterInboxProcessor(services);
        return services.AddInboxHandler<InventoryDbContext, StockIssueInboxHandler>(
            StockIssueMessageAdmission.Subscription
        );
    }

    // Both inbox features share the module's one processor; a second registration would throw.
    private static void RegisterInboxProcessor(IServiceCollection services)
    {
        if (!services.Any(item => item.ServiceType == typeof(IInboxProcessor<InventoryDbContext>)))
            services.AddPostgresInboxProcessor<InventoryDbContext>(
                InventoryDbContext.Inbox,
                new(TimeSpan.FromSeconds(1))
            );
    }

    public static IServiceCollection AddStockPositionQueries(this IServiceCollection services)
    {
        services.TryAddScoped(provider => new InlineStateReader<EventStream, StockPositionStateRow>(
            provider.GetRequiredService<InventoryDbContext>()
        ));
        return services.AddScoped<IStockPositionQueries, StockPositionQueries>();
    }
}
