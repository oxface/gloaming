using Gloaming.Samples.Wholesale.Inventory;
using Gloaming.Samples.Wholesale.Inventory.Contracts;
using Gloaming.Tenancy;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.Worker;

// The demonstration stock of either transport, which the worker writes on its restricted
// Inventory login like every other operator command.
public static class ReservationStockSeed
{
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
