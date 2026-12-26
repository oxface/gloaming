namespace Gloaming.Samples.Wholesale.Sales.Contracts;

public sealed record StockReservationLine(
    Guid StockPositionId,
    long ExpectedVersion,
    decimal Quantity
);
