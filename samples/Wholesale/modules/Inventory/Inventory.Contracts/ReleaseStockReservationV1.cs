using System.Text.Json.Serialization;

namespace Gloaming.Samples.Wholesale.Inventory.Contracts;

/// <summary>Releases a reservation using current stock state, including after unrelated stock changes.</summary>
public sealed record ReleaseStockReservationV1([property: JsonRequired] Guid ReservationId);
