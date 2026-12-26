namespace Gloaming.Samples.Wholesale.Inventory.Contracts;

public sealed record ReceiveStock(
    Guid Id,
    long ExpectedVersion,
    IReadOnlyList<StockReceipt> Receipts
);
