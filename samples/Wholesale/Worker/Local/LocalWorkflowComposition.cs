using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Hosting;
using Gloaming.Messaging.Postgres;
using Gloaming.Samples.Wholesale.Access.Contracts;
using Gloaming.Samples.Wholesale.Inventory;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Worker.Local.Delivery;
using Gloaming.Tenancy;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.Worker.Local;

// The host registers Sales first: AddSalesDatabase for setup and the cross-Organization run role,
// AddSalesOperatorDatabase for one-Organization operator roles.
public static class LocalWorkflowComposition
{
    public static IServiceCollection AddLocalReservationDemo(
        this IServiceCollection services,
        string inventoryConnection,
        AdmittedOrganizations organizations,
        TimeSpan? leaseDuration = null
    )
    {
        ArgumentNullException.ThrowIfNull(organizations);

        services.AddSingleton(organizations);
        services.AddScoped<TenantContextAccessor>();
        services.AddScoped<ITenantContextAccessor>(provider =>
            provider.GetRequiredService<TenantContextAccessor>()
        );
        services.AddScoped<ITenantContextInitializer>(provider =>
            provider.GetRequiredService<TenantContextAccessor>()
        );
        services.AddInventoryDatabase(inventoryConnection);
        services.AddStockReservationOrders();
        services.AddStockPositionCommands();
        services.AddStockPositionQueries();
        services.AddStockPositionHistory();
        services.AddStockReservationInbox();
        services.AddStockReservationIntake();
        services.AddStockReservationOutcomeIntake();
        var options = new OutboxDispatchOptions(
            leaseDuration ?? TimeSpan.FromSeconds(10),
            TimeSpan.FromMilliseconds(100)
        );
        services.AddPostgresOutboxDispatcher<SalesDbContext, ReservationCommandPublisher>(
            SalesDbContext.Outbox,
            options with
            {
                RouteKeys = ["inventory.reserve-stock", "inventory.release-reservation"],
            }
        );
        services.AddPostgresOutboxDispatcher<InventoryDbContext, ReservationOutcomePublisher>(
            InventoryDbContext.Outbox,
            options
        );
        return services;
    }

    public static IServiceCollection AddLocalReservationWorkers(this IServiceCollection services)
    {
        var polling = new WorkerPollingOptions(
            TimeSpan.FromMilliseconds(50),
            TimeSpan.FromMilliseconds(100)
        );
        services.AddScoped<
            IOutboxConnectionSource<SalesDbContext>,
            EfOutboxConnectionSource<SalesDbContext>
        >();
        services.AddOutboxWorker<SalesDbContext>(polling);
        services.AddScoped<
            IOutboxConnectionSource<InventoryDbContext>,
            EfOutboxConnectionSource<InventoryDbContext>
        >();
        services.AddOutboxWorker<InventoryDbContext>(polling);
        services.AddScoped<
            IInboxTransactionSource<InventoryDbContext>,
            EfInboxTransactionSource<InventoryDbContext>
        >();
        services.AddInboxWorker<InventoryDbContext>(
            StockReservationAdmission.Subscription,
            polling
        );
        services.AddScoped<
            IInboxTransactionSource<SalesDbContext>,
            EfInboxTransactionSource<SalesDbContext>
        >();
        services.AddInboxWorker<SalesDbContext>(
            StockReservationReplyAdmission.Subscription,
            polling
        );
        return services;
    }
}
