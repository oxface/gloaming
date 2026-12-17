using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Reservations.Broker;

internal static class SalesStorage
{
    // Sales module setup alone, as the tables' owner: what the Sales setup roles require first.
    internal static async Task MigrateAsync(string owner, CancellationToken token)
    {
        var options = new DbContextOptionsBuilder<SalesDbContext>();
        SalesDatabase.Configure(options, owner);
        using var tenant = new TenantContextAccessor();
        await using var sales = new SalesDbContext(options.Options, tenant);
        await sales.Database.MigrateAsync(token);
    }
}
