namespace Gloaming.Samples.Wholesale.Sales.DraftOrders;

internal sealed class DraftOrderLineRow
{
    public Guid Id { get; set; }
    public Guid OrderId { get; set; }
    public required string OrganizationKey { get; set; }
    public required string Sku { get; set; }
    public decimal Quantity { get; set; }
    public decimal UnitPrice { get; set; }

    internal static DraftOrderLineRow Create(DraftOrderRow parent, OrderLine line) =>
        new()
        {
            Id = line.Id,
            OrderId = parent.Id,
            OrganizationKey = parent.OrganizationKey,
            Sku = line.Sku,
            Quantity = line.Quantity,
            UnitPrice = line.Price.Amount,
        };
}
