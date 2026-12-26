namespace Gloaming.Samples.Wholesale.Sales.Contracts;

public sealed record DraftOrderSummary(
    Guid Id,
    string Code,
    long Version,
    Guid CustomerId,
    string CustomerName,
    string Currency,
    int LineCount,
    decimal Total
);
