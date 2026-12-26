namespace Gloaming.Samples.Wholesale.Sales.Contracts;

public sealed record StockReservationOrder(
    Guid OrderId,
    StockReservationOrderStatus Status,
    long Version,
    Guid FirstReservationId,
    Guid SecondReservationId,
    string? Refusal,
    string? CompensationRefusal
);
