using System.Text.Json.Serialization;

namespace Gloaming.Samples.Wholesale.Inventory.Contracts;

/// <summary>Reserves available stock under a stable business identity, independent of delivery identity.</summary>
public sealed record ReserveStockV1(
    [property: JsonRequired] Guid ReservationId,
    [property: JsonRequired] Guid StockPositionId,
    [property: JsonRequired] long ExpectedVersion,
    [property: JsonRequired] decimal Quantity
);
