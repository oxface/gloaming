using Gloaming.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Gloaming.Samples.PersistenceDemo.Sales;

public sealed class SalesDesignTimeFactory : IDesignTimeDbContextFactory<SalesDbContext>
{
    public SalesDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<SalesDbContext>();
        SalesDatabase.Configure(
            options,
            Environment.GetEnvironmentVariable(DemoComposition.ConnectionStringVariable)
                ?? "Host=localhost;Database=not_opened;Username=not_used;Password=not_used"
        );
        return new SalesDbContext(options.Options, new TenantContextAccessor());
    }
}
