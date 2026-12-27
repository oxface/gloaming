using Gloaming.EventReactions.ReactionEvents;

namespace Gloaming.EventReactions.Sqlite.Tests;

internal sealed class RecordOrderReceipt(DirectOrdersContext database)
    : IEventReaction<OrderSubmitted>,
        ISynchronousEventReaction<OrderSubmitted>
{
    public void Handle(OrderSubmitted eventData) =>
        database.Receipts.Add(new() { Owner = database.Owner, OrderId = eventData.Id });

    public Task HandleAsync(OrderSubmitted eventData, CancellationToken cancellationToken)
    {
        Handle(eventData);
        return Task.CompletedTask;
    }
}
