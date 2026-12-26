namespace Gloaming.Samples.Wholesale.Sales.Contracts;

public abstract record DraftOrderLineChange
{
    public sealed record Add(DraftOrderLine Line) : DraftOrderLineChange;

    public sealed record Change(Guid LineId, decimal Quantity, decimal UnitPrice)
        : DraftOrderLineChange;

    public sealed record Remove(Guid LineId) : DraftOrderLineChange;
}
