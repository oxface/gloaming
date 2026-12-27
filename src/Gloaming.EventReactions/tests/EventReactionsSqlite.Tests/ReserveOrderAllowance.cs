using Gloaming.EventReactions.ReactionEvents;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.EventReactions.Sqlite.Tests;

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
