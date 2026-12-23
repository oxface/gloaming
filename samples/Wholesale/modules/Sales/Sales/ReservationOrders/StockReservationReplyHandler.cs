using System.Data.Common;
using Gloaming.ActorIdentity;
using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Workflows;
using Gloaming.Samples.Wholesale.Access.Contracts;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Gloaming.Tenancy;

namespace Gloaming.Samples.Wholesale.Sales.ReservationOrders;

internal sealed class StockReservationReplyHandler(
    SalesDbContext database,
    AdmittedOrganizations organizations,
    IWorkflow<StartStockReservationOrder, ReservationState> workflow,
    ITenantContextInitializer tenancy,
    IActorContextInitializer actor
) : EfInboxHandler<SalesDbContext>(database)
{
    protected override async Task HandleAsync(
        IncomingMessage message,
        DbTransaction transaction,
        CancellationToken cancellationToken
    )
    {
        StockReservationReplyAdmission.Validate(message, organizations);
        tenancy.Initialize(TenantContext.ForTenant(new TenantId(message.TenantKey!)));
        actor.Initialize(
            new ActorContext(Actor.System(new ActorId(StockReservationReplyAdmission.WorkerActor)))
        );

        await workflow.HandleReplyAsync(
            new(Guid.Parse(message.CorrelationId!), message.TenantKey),
            message,
            cancellationToken
        );
        // The workflow inserts its next request on the transaction; the base class saves the process
        // and the inbox completion commits with both.
    }
}
