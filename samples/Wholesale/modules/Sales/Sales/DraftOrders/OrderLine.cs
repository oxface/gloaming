using Gloaming.Samples.Wholesale.Sales.Contracts;

namespace Gloaming.Samples.Wholesale.Sales.DraftOrders;

internal sealed record OrderLine
{
    private OrderLine(Guid id, string sku, decimal quantity, Money price)
    {
        Id = id;
        Sku = sku;
        Quantity = quantity;
        Price = price;
    }

    internal Guid Id { get; }
    internal string Sku { get; }
    internal decimal Quantity { get; }
    internal Money Price { get; }

    internal static OrderLine Create(DraftOrderLine line, string currency)
    {
        ArgumentNullException.ThrowIfNull(line);
        ArgumentOutOfRangeException.ThrowIfEqual(line.Id, Guid.Empty);
        ArgumentException.ThrowIfNullOrWhiteSpace(line.Sku);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(line.Sku.Length, 128);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(line.Quantity);

        return new(line.Id, line.Sku, line.Quantity, Money.Create(line.UnitPrice, currency));
    }

    internal DraftOrderLine ToView() => new(Id, Sku, Quantity, Price.Amount);
}
