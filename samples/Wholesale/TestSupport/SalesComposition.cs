using Gloaming.ActorIdentity;
using Gloaming.Samples.Wholesale.Api;
using Gloaming.Samples.Wholesale.Inventory;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Tenancy;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.TestSupport;

// The Sales module as the Api registers it: its contexts hold the Api's restricted logins and
// run under the HTTP row security policies. Tests seed, inject faults and inspect as the table
// owner, through OwnerContext or with SQL on the owner's connection.
internal static class SalesComposition
{
    internal const string Human = "draft-demo-human";

    // A database of its own. Each Organization has its demo customer and stock, but no draft or
    // order allowance.
    internal static async Task<ApiHostLogins> SetupAsync(
        PostgreSqlFixture postgres,
        CancellationToken token
    )
    {
        var logins = await ApiHostLogins.CreateAsync(postgres);
        await DemoSetup.MigrateAsync(logins.Owner, token);
        foreach (string organization in new[] { "wholesale-alpha", "wholesale-beta" })
        {
            await using var sales = OwnerContext(logins.Owner, organization);
            SalesDemoSeed.Stage(sales);
            await sales.SaveChangesAsync(token);
        }

        await Sql.ExecuteAsync(
            logins.Owner,
            """
            INSERT INTO inventory.stock_availability (id, organization_key, sku, available_quantity) VALUES
                (gen_random_uuid(), 'wholesale-alpha', 'DEMO-NOTEBOOK', 42),
                (gen_random_uuid(), 'wholesale-beta', 'DEMO-NOTEBOOK', 90)
            """,
            token
        );
        await ApiLogins.CreateAsync(
            logins.Owner,
            logins.Access,
            logins.Sales,
            logins.Inventory,
            token
        );
        return logins;
    }

    internal static ServiceProvider CreateProvider(
        ApiHostLogins logins,
        params IInterceptor[] interceptors
    )
    {
        var services = new ServiceCollection();
        services.AddTenantContext();
        services.AddActorContext();
        services.AddInventoryDatabase(logins.Inventory);
        services.AddInventoryQueries();
        services.AddSalesHttpDatabase(logins.Sales);
        services.AddCustomerProfiles();
        services.AddDraftOrderQueries();
        services.AddDraftOrderCommands();
        if (interceptors.Length > 0)
        {
            services.AddDbContext<SalesDbContext>(options => options.AddInterceptors(interceptors));
            services.AddDbContext<InventoryDbContext>(options =>
                options.AddInterceptors(interceptors)
            );
        }

        return services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
    }

    // One operation of the human actor. The Api takes both contexts from the admitted request.
    internal static AsyncServiceScope CreateScope(
        ServiceProvider provider,
        string organization = "wholesale-alpha"
    )
    {
        var scope = provider.CreateAsyncScope();
        scope
            .ServiceProvider.GetRequiredService<ITenantContextInitializer>()
            .Initialize(TenantContext.ForTenant(new TenantId(organization)));
        scope
            .ServiceProvider.GetRequiredService<IActorContextInitializer>()
            .Initialize(new ActorContext(Actor.Human(new ActorId(Human))));
        return scope;
    }

    // Sales as the table owner, through the ordinary tenant filters. The policies do not hold the
    // owner, who is the container's superuser.
    internal static SalesDbContext OwnerContext(
        string owner,
        string organization = "wholesale-alpha"
    )
    {
        var options = new DbContextOptionsBuilder<SalesDbContext>();
        SalesDatabase.Configure(options, owner);
        var tenant = new TenantContextAccessor();
        tenant.Initialize(TenantContext.ForTenant(new TenantId(organization)));
        return new SalesDbContext(options.Options, tenant);
    }
}
