using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Persistence.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.Inventory;

public static class InventoryDatabase
{
    public static IServiceCollection AddInventoryDatabase(
        this IServiceCollection services,
        string connection
    )
    {
        services.AddDbContext<InventoryDbContext>(options => Configure(options, connection));
        return services.AddTenantOwnershipValidation<InventoryDbContext>();
    }

    public static void Configure(DbContextOptionsBuilder options, string connectionString) =>
        options.UseNpgsql(connectionString, postgres =>
            postgres.MigrationsHistoryTable("__EFMigrationsHistory", "inventory")
        );
}
