using Gloaming.Persistence.EntityFrameworkCore;
using Gloaming.Samples.PersistenceDemo.Inventory;
using Gloaming.Samples.PersistenceDemo.Sales;
using Gloaming.Tenancy;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.PersistenceDemo;

public static class DemoComposition
{
    internal const string ConnectionStringVariable = "PERSISTENCE_DEMO_CONNECTION_STRING";

    public static ServiceCollection CreateServices(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        var services = new ServiceCollection();
        services.AddTenantContext();
        services.AddDbContext<InventoryDbContext>(options =>
            InventoryDatabase.Configure(options, connectionString)
        );
        services.AddDbContext<SalesDbContext>(options =>
            SalesDatabase.Configure(options, connectionString)
        );
        // Each registration also installs the save coordinator, which runs the guard on every save.
        services.AddTenantOwnershipValidation<InventoryDbContext>();
        services.AddTenantOwnershipValidation<SalesDbContext>();
        return services;
    }
}
