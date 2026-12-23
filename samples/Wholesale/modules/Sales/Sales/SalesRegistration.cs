using Gloaming.Auditing.EntityFrameworkCore;
using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.Workflows.EntityFrameworkCore;
using Gloaming.Samples.Wholesale.Access.Contracts;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Gloaming.Samples.Wholesale.Sales;

public static class SalesRegistration
{
    /// <summary>Exposes durable in-process outcome receipt; compose with reservation workflow registration.</summary>
    /// <remarks>The host registers the deployment's <see cref="AdmittedOrganizations"/>.</remarks>
    public static IServiceCollection AddStockReservationOutcomeIntake(
        this IServiceCollection services
    ) =>
        services.AddSingleton<
            IStockReservationOutcomeIntake,
            ReservationOrders.StockReservationOutcomeIntake
        >();

    public static IServiceCollection AddDraftOrderCommands(this IServiceCollection services)
    {
        services.AddDraftOrderAuthorization();
        services.AddScoped<DraftOrders.DraftOrderStaging>();
        return services.AddScoped<IDraftOrderCommands, DraftOrders.DraftOrderCommands>();
    }

    public static IServiceCollection AddDraftOrderQueries(this IServiceCollection services)
    {
        services.AddDraftOrderAuthorization();
        return services.AddScoped<IDraftOrderQueries, DraftOrders.DraftOrderQueries>();
    }

    public static IServiceCollection AddDraftOrderAuthorization(this IServiceCollection services)
    {
        services.TryAddScoped<DraftOrders.DraftOrderAuthorization>();
        services.TryAddScoped<IDraftOrderAuthorization>(provider =>
            provider.GetRequiredService<DraftOrders.DraftOrderAuthorization>()
        );
        return services;
    }

    /// <summary>Registers the compensating two-line process, leaving transport and worker hosting explicit.</summary>
    /// <remarks>The host registers the deployment's <see cref="AdmittedOrganizations"/>.</remarks>
    public static IServiceCollection AddStockReservationOrders(this IServiceCollection services)
    {
        services.AddPostgresOutbox<SalesDbContext>(SalesDbContext.Outbox);
        services.AddPostgresInbox<SalesDbContext>(SalesDbContext.Inbox);
        services.AddPostgresInboxProcessor<SalesDbContext>(
            SalesDbContext.Inbox,
            new(TimeSpan.FromSeconds(1))
        );
        services.AddWorkflow<
            SalesDbContext,
            StartStockReservationOrder,
            ReservationOrders.ReservationState
        >(ReservationOrders.ReservationWorkflow.Define());
        services.AddInboxHandler<SalesDbContext, ReservationOrders.StockReservationReplyHandler>(
            StockReservationReplyAdmission.Subscription
        );
        return services.AddScoped<
            IStockReservationOrders,
            ReservationOrders.StockReservationOrders
        >();
    }

    public static IServiceCollection AddCustomerProfiles(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<IAudit<SalesDbContext>, EfAudit<SalesDbContext>>();
        services.AddScoped<SalesAudit>();
        return services.AddScoped<ICustomerProfiles, CustomerProfiles>();
    }
}
