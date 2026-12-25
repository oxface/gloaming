using Gloaming.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Gloaming.Samples.PersistenceDemo.Inventory;

public sealed class InventoryDesignTimeFactory : IDesignTimeDbContextFactory<InventoryDbContext>
{
    public InventoryDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<InventoryDbContext>();
        InventoryDatabase.Configure(
            options,
            Environment.GetEnvironmentVariable(DemoComposition.ConnectionStringVariable)
                ?? "Host=localhost;Database=not_opened;Username=not_used;Password=not_used"
        );
        return new InventoryDbContext(options.Options, new TenantContextAccessor());
    }
}
