using Gloaming.EntityFrameworkCore;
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
        services.AddScoped<TenantContextAccessor>();
        services.AddScoped<ITenantContextAccessor>(provider =>
            provider.GetRequiredService<TenantContextAccessor>()
        );
        services.AddScoped<ITenantContextInitializer>(provider =>
            provider.GetRequiredService<TenantContextAccessor>()
        );
        // The save coordinator runs each context's tenant guard on every save.
        services.AddTenantOwnershipValidation<InventoryDbContext, string>(context =>
            context.RequiredOrganizationKey
        );
        services.AddTenantOwnershipValidation<SalesDbContext, string>(context =>
            context.RequiredOrganizationKey
        );
        services.AddDbContext<InventoryDbContext>(
            (provider, options) =>
            {
                InventoryDatabase.Configure(options, connectionString);
                options.ConfigureGloamingCapabilities<InventoryDbContext>(provider);
            }
        );
        services.AddDbContext<SalesDbContext>(
            (provider, options) =>
            {
                SalesDatabase.Configure(options, connectionString);
                options.ConfigureGloamingCapabilities<SalesDbContext>(provider);
            }
        );
        return services;
    }
}
