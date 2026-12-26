namespace Gloaming.Samples.Wholesale.Inventory.Contracts;

public sealed record IssueStock(Guid Id, long ExpectedVersion, IReadOnlyList<StockIssue> Issues);
