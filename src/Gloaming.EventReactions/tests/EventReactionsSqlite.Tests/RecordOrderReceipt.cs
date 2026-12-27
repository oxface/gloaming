using Gloaming.EventReactions.ReactionFacts;

namespace Gloaming.EventReactions.Sqlite.Tests;

internal sealed class RecordOrderReceipt(DirectOrdersContext database)
    : IEventReaction<OrderSubmitted>,
        ISynchronousEventReaction<OrderSubmitted>
{
    public void Handle(OrderSubmitted fact) =>
        database.Receipts.Add(new() { Owner = database.Owner, OrderId = fact.Id });

    public Task HandleAsync(OrderSubmitted fact, CancellationToken cancellationToken)
    {
        Handle(fact);
        return Task.CompletedTask;
    }
}
