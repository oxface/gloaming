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
    IActorContextInitializer actor,
    ITenantContextAccessor tenantContext,
    IActorContextAccessor actorContext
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

        await HandleAdmittedAsync(message, cancellationToken);
    }

    // The caller has validated the message.
    internal async Task HandleAdmittedAsync(
        IncomingMessage message,
        CancellationToken cancellationToken
    )
    {
        if (
            tenantContext.Current.RequireTenant().Value != message.TenantKey
            || actorContext.Current.Actor
                != Actor.System(new ActorId(StockReservationReplyAdmission.WorkerActor))
        )
            throw new InvalidDataException(
                "The reservation reply does not match the admitted worker operation."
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

// The host established this immutable operation before the worker's transaction source began
// the step's RLS transaction through the context.
internal sealed class AdmittedStockReservationReplyHandler(
    SalesDbContext database,
    AdmittedOrganizations organizations,
    StockReservationReplyHandler handler
) : EfInboxHandler<SalesDbContext>(database)
{
    protected override Task HandleAsync(
        IncomingMessage message,
        DbTransaction transaction,
        CancellationToken cancellationToken
    )
    {
        StockReservationReplyAdmission.Validate(message, organizations);

        return handler.HandleAdmittedAsync(message, cancellationToken);
    }
}
