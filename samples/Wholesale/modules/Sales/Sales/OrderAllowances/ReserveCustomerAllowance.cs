using Gloaming.EventReactions;
using Gloaming.Samples.Wholesale.Sales.DraftOrders;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Samples.Wholesale.Sales.OrderAllowances;

internal sealed class ReserveCustomerAllowance(SalesDbContext database)
    : IEventReaction<DraftSubmitted>,
        ISynchronousEventReaction<DraftSubmitted>
{
    public void Handle(DraftSubmitted eventData) =>
        Reserve(
            eventData,
            database.OrderAllowances.SingleOrDefault(row =>
                row.CustomerId == eventData.CustomerId && row.Currency == eventData.Total.Currency
            )
        );

    public async Task HandleAsync(DraftSubmitted eventData, CancellationToken cancellationToken) =>
        Reserve(
            eventData,
            await database.OrderAllowances.SingleOrDefaultAsync(
                row =>
                    row.CustomerId == eventData.CustomerId
                    && row.Currency == eventData.Total.Currency,
                cancellationToken
            )
        );

    private static void Reserve(DraftSubmitted eventData, OrderAllowanceRow? row)
    {
        // Required handling never skips a submission without an allowance in its currency.
        if (row is null)
            throw new OrderAllowanceUnavailableException(
                eventData.CustomerId,
                eventData.Total.Currency
            );

        var candidate = row.ToAggregate().Reserve(eventData.Total);
        row.Reserved = candidate.Reserved.Amount;
        row.Version = candidate.Version;
    }
}
