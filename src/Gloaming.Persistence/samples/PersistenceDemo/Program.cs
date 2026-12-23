using Gloaming.Persistence.EntityFrameworkCore;
using Gloaming.Samples.PersistenceDemo;
using Gloaming.Samples.PersistenceDemo.Inventory;
using Gloaming.Samples.PersistenceDemo.Sales;
using Gloaming.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

string connection = Environment.GetEnvironmentVariable(DemoComposition.ConnectionStringVariable)
    ?? throw new InvalidOperationException(
        $"Set {DemoComposition.ConnectionStringVariable} to a disposable database."
    );

await using var provider = DemoComposition
    .CreateServices(connection)
    .BuildServiceProvider(
        new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
    );

// The application explicitly owns migration order; each module has its own history.
await using (var setup = provider.CreateAsyncScope())
{
    await setup.ServiceProvider.GetRequiredService<InventoryDbContext>().Database.MigrateAsync();
    await setup.ServiceProvider.GetRequiredService<SalesDbContext>().Database.MigrateAsync();
}

foreach (
    var (organization, quantity, customerName) in new[]
    {
        ("demo-alpha", 42, "Alpha Retail"),
        ("demo-beta", 7, "Beta Retail"),
    }
)
{
    await using var scope = provider.CreateAsyncScope();
    scope
        .ServiceProvider.GetRequiredService<ITenantContextInitializer>()
        .Initialize(TenantContext.ForTenant(new TenantId(organization)));
    var inventory = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
    await using (var transaction = await inventory.Database.BeginTransactionAsync())
    {
        if (!await inventory.Stock.AnyAsync(row => row.Sku == "WIDGET"))
            inventory.Stock.Add(
                new StockReference
                {
                    Id = Guid.NewGuid(),
                    OrganizationKey = organization,
                    Sku = "WIDGET",
                    Quantity = quantity,
                }
            );

        await inventory.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    var stock = await inventory.Stock.AsNoTracking().SingleAsync(row => row.Sku == "WIDGET");
    Console.WriteLine($"{organization}: WIDGET availability={stock.Quantity}");

    // This second transaction belongs to Sales; no transaction spans the two contexts.
    var sales = scope.ServiceProvider.GetRequiredService<SalesDbContext>();
    await using (var transaction = await sales.Database.BeginTransactionAsync())
    {
        if (!await sales.Customers.AnyAsync(row => row.Code == "BUYER"))
            sales.Customers.Add(
                new CustomerReference
                {
                    Id = Guid.NewGuid(),
                    OrganizationKey = organization,
                    Code = "BUYER",
                    DisplayName = customerName,
                    Version = 1,
                }
            );

        await sales.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    var customer = await sales.Customers.AsNoTracking().SingleAsync(row => row.Code == "BUYER");
    Console.WriteLine($"{organization}: BUYER customer={customer.DisplayName}");
}

// Both tenants now have rows. A scope sees only its own, and ownership validation refuses to
// save a row for another tenant.
await using (var scope = provider.CreateAsyncScope())
{
    scope
        .ServiceProvider.GetRequiredService<ITenantContextInitializer>()
        .Initialize(TenantContext.ForTenant(new TenantId("demo-alpha")));
    var inventory = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
    bool visible = await inventory.Stock.AnyAsync(row => row.OrganizationKey == "demo-beta");
    Console.WriteLine($"demo-alpha: sees demo-beta stock={visible}");

    inventory.Stock.Add(
        new StockReference
        {
            Id = Guid.NewGuid(),
            OrganizationKey = "demo-beta",
            Sku = "GADGET",
            Quantity = 1,
        }
    );
    try
    {
        await inventory.SaveChangesAsync();
    }
    catch (TenantOwnershipException refused)
    {
        Console.WriteLine($"demo-alpha: refused a demo-beta row: {refused.Reason}");
    }
}
