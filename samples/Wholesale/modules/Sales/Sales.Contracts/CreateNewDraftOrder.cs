namespace Gloaming.Samples.Wholesale.Sales.Contracts;

public sealed record CreateNewDraftOrder(
    Guid OperationId,
    Guid CustomerId,
    string Currency,
    decimal TotalLimit,
    IReadOnlyList<DraftOrderLine> Lines
);
