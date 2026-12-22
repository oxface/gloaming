using Gloaming.ActorIdentity;
using Gloaming.Samples.Wholesale.Access.Contracts;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Tenancy;
using Microsoft.Extensions.DependencyInjection;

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
        // Registered here rather than by AddTenantContext and AddActorContext: each scope's holders
        // arrive initialized, because row security needs the tenant when the worker begins the
        // step's transaction, before any delivery is read.
        services.AddScoped(_ =>
        {
            var tenant = new TenantContextAccessor();
            tenant.Initialize(TenantContext.ForTenant(new TenantId(organization)));
            return tenant;
        });
        services.AddScoped<ITenantContextAccessor>(provider =>
            provider.GetRequiredService<TenantContextAccessor>()
        );
        services.AddScoped<ITenantContextInitializer>(provider =>
            provider.GetRequiredService<TenantContextAccessor>()
        );
        services.AddScoped(_ =>
        {
            var actor = new ActorContextAccessor();
            actor.Initialize(
                new ActorContext(
                    Actor.System(new ActorId(StockReservationReplyAdmission.WorkerActor))
                )
            );
            return actor;
        });
        services.AddScoped<IActorContextAccessor>(provider =>
            provider.GetRequiredService<ActorContextAccessor>()
        );
        services.AddScoped<IActorContextInitializer>(provider =>
            provider.GetRequiredService<ActorContextAccessor>()
        );
        services.AddSalesReservationReplyDatabase(runtimeConnection);
        return services.AddAdmittedStockReservationReplies();
    }
}
