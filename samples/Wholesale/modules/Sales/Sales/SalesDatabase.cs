using Gloaming.Auditing.EntityFrameworkCore;
using Gloaming.CommandReceipts.EntityFrameworkCore.Postgres;
using Gloaming.EntityFrameworkCore;
using Gloaming.EventReactions.EntityFrameworkCore;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Workflows.EntityFrameworkCore;
using Gloaming.Persistence.EntityFrameworkCore;
using Gloaming.Persistence.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.Sales;

public static class SalesDatabase
{
    /// <summary>Registers Sales without row security, for trusted hosts such as the workflow workers
    /// that rely on EF filters and save validation, without database tenant enforcement.</summary>
    public static IServiceCollection AddSalesDatabase(
        this IServiceCollection services,
        string connection
    ) =>
        AddCapabilities(services)
            .AddDbContext<SalesDbContext>(
                (provider, options) =>
                {
                    Configure(options, connection);
                    options.ConfigureGloamingCapabilities<SalesDbContext>(provider);
                }
            );

    /// <summary>Registers Sales for the HTTP host: PostgreSQL row security over the profile,
    /// draft, allowance, audit and receipt tables that
    /// <see cref="SalesRowSecurityPolicies.ApplyHttpAsync"/> deploys.</summary>
    public static IServiceCollection AddSalesHttpDatabase(
        this IServiceCollection services,
        string connection
    ) => AddRowSecurity<SalesRowSecurityModelCustomizer>(services, connection);

    // Native EF caches one model per customizer, so each policy set selects its own model while
    // sharing the registered capabilities and the row security interceptor.
    internal static IServiceCollection AddRowSecurity<TCustomizer>(
        IServiceCollection services,
        string connection
    )
        where TCustomizer : IModelCustomizer
    {
        AddCapabilities(services).AddPostgresTenantRowSecurity<SalesDbContext>();
        return services.AddDbContext<SalesDbContext>(
            (provider, options) =>
            {
                Configure(options, connection);
                options.ReplaceService<IModelCustomizer, TCustomizer>();
                options.UseRls<SalesDbContext>(provider);
            }
        );
    }

    public static void Configure(DbContextOptionsBuilder options, string connectionString) =>
        options.UseNpgsql(connectionString, postgres =>
            postgres.MigrationsHistoryTable("__EFMigrationsHistory", "sales")
        );

    private static IServiceCollection AddCapabilities(IServiceCollection services)
    {
        services.AddTenantOwnershipValidation<SalesDbContext, string>(context =>
            context.RequiredOrganizationKey
        );
        services.AddAuditValidation<SalesDbContext>();
        services.AddPostgresCommandReceipts<SalesDbContext>();
        services.AddInboxValidation<SalesDbContext>();
        services.AddOutboxValidation<SalesDbContext>();
        services.AddWorkflowValidation<SalesDbContext>();
        return services.AddEventReactions<SalesDbContext, SalesModule>(events =>
            events.AddReaction<
                DraftOrders.DraftSubmitted,
                OrderAllowances.ReserveCustomerAllowance
            >()
        );
    }
}
