using System.Text.Json.Serialization;

namespace Gloaming.Samples.Wholesale.Inventory.Contracts;

/// <summary>A release outcome acknowledges compensation; a refusal requires consumer intervention.</summary>
public sealed record StockReservationReleasedV1(
    [property: JsonRequired] Guid ReservationId,
    [property: JsonRequired] StockReservationReleaseDecision Decision
);
