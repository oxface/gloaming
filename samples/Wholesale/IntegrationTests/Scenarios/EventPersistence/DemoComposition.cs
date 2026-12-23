using Gloaming.ActorIdentity;
using Gloaming.Samples.Wholesale.Inventory;
using Gloaming.Samples.Wholesale.Inventory.StockPositions;
using Gloaming.Tenancy;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Scenarios.EventPersistence;

public static class DemoComposition
{
    public static ServiceCollection CreateServices(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        var services = new ServiceCollection();
        services.AddScoped<DemoClock>();
        services.AddScoped<TimeProvider>(provider => provider.GetRequiredService<DemoClock>());
        services.AddTenantContext();
        services.AddActorContext();
        services.AddInventoryDatabase(connectionString);
        services.AddScoped<StockPositionHistoryReader>();
        services.AddStockPositionCommands();
        services.AddStockPositionQueries();
        return services;
    }
}
