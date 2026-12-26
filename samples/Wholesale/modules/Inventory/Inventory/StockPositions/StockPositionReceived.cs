using System.Text.Json.Serialization;

namespace Gloaming.Samples.Wholesale.Inventory.StockPositions;

// The durable alias stays stock-position.received; CLR naming is consumer-owned.
internal sealed record StockPositionReceived(
    [property: JsonRequired, JsonPropertyName("receivedQuantity")] decimal Quantity,
    string? DeliveryReference = null
) : IStockPositionEvent;
