using Gloaming.ActorIdentity;
using Gloaming.Samples.Wholesale.Access.Contracts;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Gloaming.Samples.Wholesale.Worker.Broker;

// A consumer admission policy, not tenant discovery or a global message bootstrap protocol.
public static class SalesReplyProcessing
{
    public static IServiceCollection AddSalesReservationReplyProcessing(
        this IServiceCollection services,
        string runtimeConnection,
        AdmittedOrganizations organizations,
        string organization
    )
    {
        ArgumentNullException.ThrowIfNull(organizations);

        if (!organizations.Admits(organization))
            throw new InvalidOperationException(
                "Sales reply processing requires an Organization from "
                    + AdmittedOrganizationsConfiguration.Section
                    + "."
            );

        services.AddSingleton(organizations);
        // Each scope's holders arrive initialized: row security needs the tenant when the worker
        // begins the step's transaction, before any delivery is read.
        services.AddTenantContext();
        services.Replace(
            ServiceDescriptor.Scoped(_ =>
            {
                var tenant = new TenantContextAccessor();
                tenant.Initialize(TenantContext.ForTenant(new TenantId(organization)));
                return tenant;
            })
        );
        services.AddActorContext();
        services.Replace(
            ServiceDescriptor.Scoped(_ =>
            {
                var actor = new ActorContextAccessor();
                actor.Initialize(
                    new ActorContext(
                        Actor.System(new ActorId(StockReservationReplyAdmission.WorkerActor))
                    )
                );
                return actor;
            })
        );
        services.AddSalesReservationReplyDatabase(runtimeConnection);
        return services.AddAdmittedStockReservationReplies();
    }
}
