using Gloaming.EventReactions.ReactionFacts;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.EventReactions.Sqlite.Tests;

internal sealed class ReleaseOrderAllowance(DirectOrdersContext database)
    : IEventReaction<OrderDeleted>,
        ISynchronousEventReaction<OrderDeleted>
{
    public void Handle(OrderDeleted fact)
    {
        var allocation = database.Allocations.Single(row => row.OrderId == fact.Id);
        CheckAmount(fact, allocation);
        database.Allowances.Single().Release(fact.Amount);
        database.Allocations.Remove(allocation);
        database.Receipts.Remove(database.Receipts.Single(row => row.OrderId == fact.Id));
    }

    public async Task HandleAsync(OrderDeleted fact, CancellationToken cancellationToken)
    {
        var allocation = await database.Allocations.SingleAsync(
            row => row.OrderId == fact.Id,
            cancellationToken
        );
        CheckAmount(fact, allocation);
        (await database.Allowances.SingleAsync(cancellationToken)).Release(fact.Amount);
        database.Allocations.Remove(allocation);
        database.Receipts.Remove(
            await database.Receipts.SingleAsync(row => row.OrderId == fact.Id, cancellationToken)
        );
    }

    private static void CheckAmount(OrderDeleted fact, DirectAllocation allocation)
    {
        if (allocation.Amount != fact.Amount)
            throw new InvalidOperationException("Deletion differs from the accepted allocation.");
    }
}
