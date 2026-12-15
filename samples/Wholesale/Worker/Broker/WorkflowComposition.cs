using Gloaming.Samples.Wholesale.Access.Contracts;
using Gloaming.Samples.Wholesale.Inventory;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Tenancy;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.Worker.Broker;

/// <summary>Editable composition; module contexts remain distinct even when hosted together. The
/// host registers Sales first: <see cref="SalesDatabase.AddSalesDatabase"/> for setup and the
/// cross-Organization <c>run</c> role, <see cref="SalesDatabase.AddSalesOperatorDatabase"/> for
/// one-Organization operator roles.</summary>
public static class WorkflowComposition
{
    public static IServiceCollection AddWorkflowDemo(
        this IServiceCollection services,
        string inventoryConnection,
        AdmittedOrganizations organizations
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
        services.AddStockIssueRequests();
        services.AddStockReservationOrders();
        services.AddStockPositionCommands();
        services.AddStockPositionQueries();
        services.AddStockPositionHistory();
        services.AddStockIssueInbox();
        services.AddStockReservationInbox();
        return services;
    }
}
