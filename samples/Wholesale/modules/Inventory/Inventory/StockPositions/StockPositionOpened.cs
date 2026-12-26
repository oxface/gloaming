using System.Text.Json.Serialization;

namespace Gloaming.Samples.Wholesale.Inventory.StockPositions;

internal sealed record StockPositionOpened(
    [property: JsonRequired] Guid StockItemId,
    [property: JsonRequired] Guid StockingLocationId,
    [property: JsonRequired] string BaseUnitCode
) : IStockPositionEvent;
