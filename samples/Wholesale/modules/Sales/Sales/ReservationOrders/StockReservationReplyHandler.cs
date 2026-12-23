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

        // The workflow writes its row and its next request on the transaction, and the inbox
        // completion commits with both.
        await workflow.HandleReplyAsync(
            transaction,
            new(Guid.Parse(message.CorrelationId!), message.TenantKey),
            message,
            cancellationToken
        );
    }
}
