using Gloaming.Samples.Wholesale.Sales.Contracts;

namespace Gloaming.Samples.Wholesale.Sales.DraftOrders;

internal sealed class DraftOrderRow
{
    public Guid Id { get; set; }
    public required string OrganizationKey { get; set; }
    public Guid CustomerId { get; set; }
    public required string Code { get; set; }
    public long Version { get; set; }
    public bool IsSubmitted { get; set; }
    public required string Currency { get; set; }
    public decimal TotalLimit { get; set; }
    public List<DraftOrderLineRow> Lines { get; } = [];

    internal DraftOrderAggregate ToAggregate() =>
        DraftOrderAggregate.FromState(
            Id,
            CustomerId,
            Code,
            Version,
            Currency,
            TotalLimit,
            Lines.Select(line => new DraftOrderLine(
                line.Id,
                line.Sku,
                line.Quantity,
                line.UnitPrice
            )),
            IsSubmitted
        );

    internal static DraftOrderRow Create(string owner, DraftOrderAggregate aggregate)
    {
        var row = new DraftOrderRow
        {
            Id = aggregate.Id,
            OrganizationKey = owner,
            CustomerId = aggregate.CustomerId,
            Code = aggregate.Code,
            Version = aggregate.Version,
            IsSubmitted = aggregate.IsSubmitted,
            Currency = aggregate.Limit.Currency,
            TotalLimit = aggregate.Limit.Amount,
        };
        row.Lines.AddRange(aggregate.Lines.Select(line => DraftOrderLineRow.Create(row, line)));
        return row;
    }
}
