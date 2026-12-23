using Gloaming.Samples.Wholesale.Sales.Contracts;

namespace Gloaming.Samples.Wholesale.Sales.DraftOrders;

// A create decision with the identity and code Sales assigned.
internal sealed record CreateDraftOrder(
    Guid Id,
    Guid CustomerId,
    string Code,
    string Currency,
    decimal TotalLimit,
    IReadOnlyList<DraftOrderLine> Lines
);
