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
        services.AddScoped<TenantContextAccessor>();
        services.AddScoped<ITenantContextAccessor>(provider =>
            provider.GetRequiredService<TenantContextAccessor>()
        );
        services.AddScoped<ITenantContextInitializer>(provider =>
            provider.GetRequiredService<TenantContextAccessor>()
        );
        services.AddDbContext<InventoryDbContext>(options =>
            InventoryDatabase.Configure(options, connectionString)
        );
        services.AddDbContext<SalesDbContext>(options =>
            SalesDatabase.Configure(options, connectionString)
        );
        return services;
    }
}
