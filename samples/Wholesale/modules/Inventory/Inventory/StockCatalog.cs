using Gloaming.Samples.Wholesale.Inventory.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Samples.Wholesale.Inventory;

internal sealed class StockCatalog(InventoryDbContext database) : IStockCatalog
{
    public Task<StockAvailability?> ReadAsync(string sku, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sku);
        database.RequireOrganization();

        return database
            .Stock.AsNoTracking()
            .Where(row => row.Sku == sku)
            .Select(row => new StockAvailability(row.Sku, row.AvailableQuantity))
            .SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<StockAvailability>> ReadManyAsync(
        IReadOnlyCollection<string> skus,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(skus);
        database.RequireOrganization();

        return await database
            .Stock.AsNoTracking()
            .Where(row => skus.Contains(row.Sku))
            .Select(row => new StockAvailability(row.Sku, row.AvailableQuantity))
            .ToArrayAsync(cancellationToken);
    }
}
