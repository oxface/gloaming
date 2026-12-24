using Gloaming.Samples.Wholesale.Access;
using Gloaming.Samples.Wholesale.Access.Persistence;
using Gloaming.Samples.Wholesale.Inventory;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Samples.Wholesale.Api;

// Finite disposable-demo setup with the table owner's credential, ConnectionStrings:Setup. It
// migrates and seeds the modules, then creates the HTTP host's three restricted logins. A later
// run adds only what is missing: it changes no stored row and no existing login. Ordinary API
// startup never calls it. Native saves and transactions are visible here.
public static class DemoSetup
{
    internal static async Task InitializeAsync(
        IConfiguration configuration,
        CancellationToken cancellationToken
    )
    {
        var identities = DemoIdentitySetup.Read(configuration);
        string owner = configuration.GetConnectionString("Setup")
            ?? throw new InvalidOperationException(
                "Configure ConnectionStrings:Setup only for finite setup."
            );
        string access = RequireLogin(configuration, "Access");
        string sales = RequireLogin(configuration, "Sales");
        string inventory = RequireLogin(configuration, "Inventory");

        await MigrateAsync(owner, cancellationToken);
        await SeedAsync(owner, cancellationToken, identities);
        await ApiLogins.CreateAsync(owner, access, sales, inventory, cancellationToken);
    }

    public static async Task MigrateAsync(string owner, CancellationToken cancellationToken)
    {
        var accessOptions = new DbContextOptionsBuilder<AccessDbContext>();
        AccessDatabase.Configure(accessOptions, owner);
        await using (var access = new AccessDbContext(accessOptions.Options))
            await access.Database.MigrateAsync(cancellationToken);

        using var migrationTenant = new TenantContextAccessor();
        var inventoryOptions = new DbContextOptionsBuilder<InventoryDbContext>();
        InventoryDatabase.Configure(inventoryOptions, owner);
        await using (
            var inventory = new InventoryDbContext(inventoryOptions.Options, migrationTenant)
        )
            await inventory.Database.MigrateAsync(cancellationToken);

        var salesOptions = new DbContextOptionsBuilder<SalesDbContext>();
        SalesDatabase.Configure(salesOptions, owner);
        await using var sales = new SalesDbContext(salesOptions.Options, migrationTenant);
        await sales.Database.MigrateAsync(cancellationToken);
    }

    public static async Task SeedAsync(
        string owner,
        CancellationToken cancellationToken,
        DemoAccessIdentities? identities = null
    )
    {
        // The finite setup saves through the save coordinator, as the HTTP host's contexts do.
        await using var accessServices = new ServiceCollection()
            .AddAccessDatabase(owner)
            .BuildServiceProvider(validateScopes: true);
        await using (var accessScope = accessServices.CreateAsyncScope())
        {
            var access = accessScope.ServiceProvider.GetRequiredService<AccessDbContext>();
            await using var transaction = await access.Database.BeginTransactionAsync(
                cancellationToken
            );
            if (!await AccessDemoSeed.IsStagedAsync(access, cancellationToken))
            {
                AccessDemoSeed.Stage(access, identities);
                await access.SaveChangesAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }

        var options = new DbContextOptionsBuilder<InventoryDbContext>();
        InventoryDatabase.Configure(options, owner);
        foreach (
            var (organization, quantity) in new[] { ("wholesale-alpha", 42), ("wholesale-beta", 7) }
        )
        {
            using var tenant = new TenantContextAccessor();
            tenant.Initialize(TenantContext.ForTenant(new TenantId(organization)));
            await using var inventory = new InventoryDbContext(options.Options, tenant);
            await using var transaction = await inventory.Database.BeginTransactionAsync(
                cancellationToken
            );
            if (!await InventoryDemoSeed.IsStagedAsync(inventory, cancellationToken))
            {
                InventoryDemoSeed.Stage(inventory, quantity);
                await inventory.SaveChangesAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            var salesOptions = new DbContextOptionsBuilder<SalesDbContext>();
            SalesDatabase.Configure(salesOptions, owner);
            await using var sales = new SalesDbContext(salesOptions.Options, tenant);
            await using var salesTransaction = await sales.Database.BeginTransactionAsync(
                cancellationToken
            );
            // An earlier run forced the Sales policies on the owner too.
            await sales.Database.ExecuteSqlAsync(
                $"SELECT set_config({SalesRowSecurityPolicies.TenantSetting}, {organization}, true)",
                cancellationToken
            );
            if (!await SalesDemoSeed.IsStagedAsync(sales, cancellationToken))
            {
                SalesDemoSeed.Stage(sales);
                SalesDemoSeed.StageOrderAllowance(sales);
                DraftOrderAccessDemoSeed.Stage(sales);
                await sales.SaveChangesAsync(cancellationToken);
            }

            await salesTransaction.CommitAsync(cancellationToken);
        }
    }

    // Check every login before any schema exists, so a bad input changes nothing.
    private static string RequireLogin(IConfiguration configuration, string name)
    {
        string connection = configuration.GetConnectionString(name)
            ?? throw new InvalidOperationException(
                $"Configure ConnectionStrings:{name} with its restricted runtime login."
            );
        var settings = new NpgsqlConnectionStringBuilder(connection);
        if (string.IsNullOrWhiteSpace(settings.Username) || string.IsNullOrEmpty(settings.Password))
            throw new InvalidOperationException(
                $"Give ConnectionStrings:{name} a runtime login name and a nonempty password."
            );

        return connection;
    }
}
