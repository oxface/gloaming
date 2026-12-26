using System.Text.Json.Serialization;

namespace Gloaming.Samples.Wholesale.Inventory.Contracts;

/// <summary>The original reserve decision; retries retain this outcome even after release.</summary>
public sealed record StockReservationDecidedV1(
    [property: JsonRequired] Guid ReservationId,
    [property: JsonRequired] Guid StockPositionId,
    [property: JsonRequired] long ExpectedVersion,
    [property: JsonRequired] decimal Quantity,
    [property: JsonRequired] StockReservationDecision Decision
);
