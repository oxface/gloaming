namespace Gloaming.Samples.Wholesale.Inventory.Contracts;

public abstract record StockPositionChangeResult
{
    public sealed record Changed(StockPositionHistory Proposed) : StockPositionChangeResult;

    public sealed record NotFound : StockPositionChangeResult;

    public sealed record Conflict : StockPositionChangeResult;

    public sealed record InsufficientStock(decimal Available, decimal Requested)
        : StockPositionChangeResult;
}
