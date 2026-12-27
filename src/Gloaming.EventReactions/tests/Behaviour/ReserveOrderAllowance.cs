using Gloaming.EventReactions.ReactionFacts;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.EventReactions.Behaviour;

internal sealed class ReserveOrderAllowance(DirectOrdersContext database)
    : IEventReaction<OrderSubmitted>,
        ISynchronousEventReaction<OrderSubmitted>
{
    public void Handle(OrderSubmitted eventData) =>
        database.Allowances.Single().Reserve(eventData.Id, eventData.Amount);

    public async Task HandleAsync(OrderSubmitted eventData, CancellationToken cancellationToken) =>
        (await database.Allowances.SingleAsync(cancellationToken)).Reserve(
            eventData.Id,
            eventData.Amount
        );
}
