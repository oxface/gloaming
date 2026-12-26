using System.Text.Json.Serialization;

namespace Gloaming.Samples.Wholesale.Inventory.StockPositions;

internal sealed record StockPositionIssued([property: JsonRequired] decimal Quantity)
    : IStockPositionEvent;
