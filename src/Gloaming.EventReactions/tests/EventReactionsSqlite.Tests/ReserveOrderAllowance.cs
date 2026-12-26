using Gloaming.EventReactions.ReactionFacts;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.EventReactions.Sqlite.Tests;

internal sealed class ReserveOrderAllowance(DirectOrdersContext database)
    : IEventReaction<OrderSubmitted>,
        ISynchronousEventReaction<OrderSubmitted>
{
    public void Handle(OrderSubmitted fact) =>
        database.Allowances.Single().Reserve(fact.Id, fact.Amount);

    public async Task HandleAsync(OrderSubmitted fact, CancellationToken cancellationToken) =>
        (await database.Allowances.SingleAsync(cancellationToken)).Reserve(fact.Id, fact.Amount);
}
