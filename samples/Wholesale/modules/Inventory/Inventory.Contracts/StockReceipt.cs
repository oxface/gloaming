namespace Gloaming.Samples.Wholesale.Inventory.Contracts;

public sealed record StockReceipt(decimal Quantity, string? DeliveryReference = null);
