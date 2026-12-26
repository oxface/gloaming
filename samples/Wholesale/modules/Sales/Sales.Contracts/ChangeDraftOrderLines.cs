namespace Gloaming.Samples.Wholesale.Sales.Contracts;

public sealed record ChangeDraftOrderLines(
    Guid Id,
    long ExpectedVersion,
    IReadOnlyList<DraftOrderLineChange> Changes
);
