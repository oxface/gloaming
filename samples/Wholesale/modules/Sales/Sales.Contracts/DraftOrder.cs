namespace Gloaming.Samples.Wholesale.Sales.Contracts;

public sealed record DraftOrder(
    Guid Id,
    Guid CustomerId,
    string Code,
    long Version,
    string Currency,
    decimal TotalLimit,
    decimal Total,
    IReadOnlyList<DraftOrderLine> Lines,
    bool IsSubmitted = false
);
