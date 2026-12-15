using Gloaming.Samples.Wholesale.Inventory;
using Gloaming.Samples.Wholesale.Inventory.Contracts;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.Worker.Local;

// Finite setup's migrations, run with the owners' connections, and the demonstration seed, which
// runs on the worker's restricted Inventory login like every other operator command.
public static class LocalWorkflowSetup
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

    public static async Task SeedAsync(
        IServiceProvider services,
        Guid stock,
        string organization,
        CancellationToken token
    )
    {
        for (int step = 1; step <= 2; step++)
        {
            await using var scope = services.CreateAsyncScope();
            scope
                .ServiceProvider.GetRequiredService<ITenantContextInitializer>()
                .Initialize(TenantContext.ForTenant(new TenantId(organization)));
            var database = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
            await using var transaction = await database.Database.BeginTransactionAsync(token);
            var commands = scope.ServiceProvider.GetRequiredService<IStockPositionCommands>();
            var result =
                step == 1
                    ? await commands.OpenAsync(
                        new(stock, Guid.NewGuid(), Guid.NewGuid(), "EA"),
                        token
                    )
                    : await commands.ReceiveAsync(new(stock, 1, [new StockReceipt(5)]), token);
            if (result is not StockPositionChangeResult.Changed)
                throw new InvalidOperationException("Seed requires a fresh stock identity.");

            await database.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
        }
    }
}
