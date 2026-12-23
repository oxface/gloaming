namespace Gloaming.Samples.Wholesale.Inventory.Contracts;

public interface IStockCatalog
{
    Task<StockAvailability?> ReadAsync(string sku, CancellationToken cancellationToken);

    // One query for all of them. A SKU without a stock item has no entry in the result.
    Task<IReadOnlyList<StockAvailability>> ReadManyAsync(
        IReadOnlyCollection<string> skus,
        CancellationToken cancellationToken
    );
}
