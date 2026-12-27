using Gloaming.Samples.Wholesale.Inventory;
using Gloaming.Samples.Wholesale.Sales;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.Worker;

// The migrations of finite setup on either transport, run with the owners' connections.
public static class WorkflowSetup
{
    public static async Task MigrateAsync(IServiceProvider services, CancellationToken token)
    {
        await using var scope = services.CreateAsyncScope();
        await scope
            .ServiceProvider.GetRequiredService<SalesDbContext>()
            .Database.MigrateAsync(token);
        await scope
            .ServiceProvider.GetRequiredService<InventoryDbContext>()
            .Database.MigrateAsync(token);
    }
}
