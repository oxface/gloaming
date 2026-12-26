namespace Gloaming.Samples.Wholesale.Sales.Contracts;

public sealed record DraftOrderPage(IReadOnlyList<DraftOrderSummary> Items, int TotalCount);
