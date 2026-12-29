using Gloaming.EventReactions.ReactionEvents;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.EventReactions.Sqlite.Tests;

internal sealed class ReleaseOrderAllowance(DirectOrdersContext database)
    : IEventReaction<OrderDeleted>,
        ISynchronousEventReaction<OrderDeleted>
{
    public void Handle(OrderDeleted eventData)
    {
        var allocation = database.Allocations.Single(row => row.OrderId == eventData.Id);
        CheckAmount(eventData, allocation);

        database.Allowances.Single().Release(eventData.Amount);
        database.Allocations.Remove(allocation);
        database.Receipts.Remove(database.Receipts.Single(row => row.OrderId == eventData.Id));
    }

    public async Task HandleAsync(OrderDeleted eventData, CancellationToken cancellationToken)
    {
        var allocation = await database.Allocations.SingleAsync(
            row => row.OrderId == eventData.Id,
            cancellationToken
        );
        CheckAmount(eventData, allocation);

        (await database.Allowances.SingleAsync(cancellationToken)).Release(eventData.Amount);
        database.Allocations.Remove(allocation);
        database.Receipts.Remove(
            await database.Receipts.SingleAsync(
                row => row.OrderId == eventData.Id,
                cancellationToken
            )
        );
    }

    private static void CheckAmount(OrderDeleted eventData, DirectAllocation allocation)
    {
        if (allocation.Amount != eventData.Amount)
            throw new InvalidOperationException("Deletion differs from the accepted allocation.");
    }
}
