using System.Text.Json.Serialization;

namespace Gloaming.Samples.Wholesale.Inventory.StockPositions;

internal sealed record StockPositionReserved(
    [property: JsonRequired] Guid ReservationId,
    [property: JsonRequired] decimal Quantity
) : IStockPositionEvent;
