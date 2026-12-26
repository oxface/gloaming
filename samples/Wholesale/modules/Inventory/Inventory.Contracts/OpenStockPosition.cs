namespace Gloaming.Samples.Wholesale.Inventory.Contracts;

public sealed record OpenStockPosition(
    Guid Id,
    Guid StockItemId,
    Guid StockingLocationId,
    string BaseUnitCode,
    long ExpectedVersion = 0
);
