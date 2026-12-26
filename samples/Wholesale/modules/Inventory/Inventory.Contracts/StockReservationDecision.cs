namespace Gloaming.Samples.Wholesale.Inventory.Contracts;

public enum StockReservationDecision
{
    Reserved = 1,
    NotFound = 2,
    Conflict = 3,
    InsufficientStock = 4,
}
