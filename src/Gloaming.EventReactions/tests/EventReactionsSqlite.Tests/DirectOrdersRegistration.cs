using Gloaming.EventReactions.EntityFrameworkCore;
using Gloaming.EventReactions.ReactionEvents;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.EventReactions.Sqlite.Tests;

public static class DirectOrdersRegistration
{
    public static IServiceCollection AddDirectOrdersModule(
        this IServiceCollection services,
        Action<DbContextOptionsBuilder> useDatabase,
        Action<
            EventReactionRegistration<DirectOrdersContext, DirectOrdersModule>
        >? configureEvents = null
    )
    {
        services.AddEventReactions<DirectOrdersContext, DirectOrdersModule>(events =>
        {
            events.CollectFrom<DirectOrder>(order => order.Events);
            events.CollectFrom<DirectAllowance>(allowance => allowance.Events);
            events.AddReaction<OrderSubmitted, ReserveOrderAllowance>();
            events.AddReaction<OrderSubmitted, RecordOrderReceipt>();
            events.AddReaction<AllowanceAllocated, RecordOrderAllocation>();
            events.AddReaction<OrderDeleted, ReleaseOrderAllowance>();
            configureEvents?.Invoke(events);
        });
        return services.AddDbContext<DirectOrdersContext>(useDatabase);
    }
}
