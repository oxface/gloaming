namespace Gloaming.Samples.Wholesale.Sales.Contracts;

public sealed record StartStockReservationOrder(
    Guid OrderId,
    StockReservationLine First,
    StockReservationLine Second
);
