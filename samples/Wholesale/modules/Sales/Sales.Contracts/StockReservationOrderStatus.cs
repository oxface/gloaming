namespace Gloaming.Samples.Wholesale.Sales.Contracts;

public enum StockReservationOrderStatus
{
    AwaitingFirst = 1,
    AwaitingSecond = 2,
    Reserved = 3,
    Releasing = 4,
    Compensated = 5,
    Declined = 6,
    NeedsAttention = 7,
}
