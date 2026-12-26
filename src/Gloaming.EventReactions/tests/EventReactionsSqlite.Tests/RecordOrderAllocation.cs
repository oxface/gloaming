using Gloaming.EventReactions.ReactionFacts;

namespace Gloaming.EventReactions.Sqlite.Tests;

internal sealed class RecordOrderAllocation(DirectOrdersContext database)
    : IEventReaction<AllowanceAllocated>,
        ISynchronousEventReaction<AllowanceAllocated>
{
    public void Handle(AllowanceAllocated fact) =>
        database.Allocations.Add(
            new()
            {
                Owner = database.Owner,
                OrderId = fact.Id,
                Amount = fact.Amount,
            }
        );

    public Task HandleAsync(AllowanceAllocated fact, CancellationToken cancellationToken)
    {
        Handle(fact);
        return Task.CompletedTask;
    }
}
