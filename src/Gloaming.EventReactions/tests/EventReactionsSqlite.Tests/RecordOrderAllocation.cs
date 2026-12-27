using Gloaming.EventReactions.ReactionEvents;

namespace Gloaming.EventReactions.Sqlite.Tests;

internal sealed class RecordOrderAllocation(DirectOrdersContext database)
    : IEventReaction<AllowanceAllocated>,
        ISynchronousEventReaction<AllowanceAllocated>
{
    public void Handle(AllowanceAllocated eventData) =>
        database.Allocations.Add(
            new()
            {
                Owner = database.Owner,
                OrderId = eventData.Id,
                Amount = eventData.Amount,
            }
        );

    public Task HandleAsync(AllowanceAllocated eventData, CancellationToken cancellationToken)
    {
        Handle(eventData);
        return Task.CompletedTask;
    }
}
