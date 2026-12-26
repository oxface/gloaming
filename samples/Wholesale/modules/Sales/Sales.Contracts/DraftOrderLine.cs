namespace Gloaming.Samples.Wholesale.Sales.Contracts;

public sealed record DraftOrderLine(Guid Id, string Sku, decimal Quantity, decimal UnitPrice);
