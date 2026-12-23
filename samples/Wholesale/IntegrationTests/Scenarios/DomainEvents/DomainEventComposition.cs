using Gloaming.ActorIdentity;
using Gloaming.Samples.Wholesale.Inventory;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Sales.DraftOrders;
using Gloaming.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Scenarios.DomainEvents;

public static class DomainEventComposition
{
    public static Guid FirstOrderId { get; } = Guid.Parse("d2100000-0000-0000-0000-000000000001");
    public static Guid SecondOrderId { get; } = Guid.Parse("d2100000-0000-0000-0000-000000000002");
    public static Guid LineId { get; } = Guid.Parse("d2100000-0000-0000-0000-000000000011");

    internal static CreateDraftOrder Request(Guid id, decimal amount) =>
        new(
            id,
            SalesDemoSeed.AlphaCustomerId,
            id.ToString("N"),
            "EUR",
            100,
            [new(LineId, "DEMO-NOTEBOOK", 1, amount)]
        );

    public static ServiceCollection CreateServices(string connection)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connection);

        var services = new ServiceCollection();
        services.AddTenantContext();
        services.AddActorContext();
        services.AddSalesDatabase(connection);
        services.AddInventoryDatabase(connection);
        services.AddInventoryQueries();
        services.AddCustomerProfiles();
        services.AddDraftOrderCommands();
        services.AddDraftOrderQueries();
        return services;
    }

    // Finite sample identities; real callers supply their own trusted admission/authorization.
    public static AsyncServiceScope CreateScope(
        ServiceProvider provider,
        string owner = "wholesale-alpha"
    )
    {
        ArgumentNullException.ThrowIfNull(provider);

        var scope = provider.CreateAsyncScope();
        scope
            .ServiceProvider.GetRequiredService<ITenantContextInitializer>()
            .Initialize(TenantContext.ForTenant(new TenantId(owner)));
        scope
            .ServiceProvider.GetRequiredService<IActorContextInitializer>()
            .Initialize(new ActorContext(Actor.Human(new ActorId("draft-demo-human"))));
        return scope;
    }

    public static async Task SetupAsync(
        ServiceProvider provider,
        CancellationToken cancellationToken
    )
    {
        await using var setup = CreateScope(provider);
        var sales = setup.ServiceProvider.GetRequiredService<SalesDbContext>();
        var inventory = setup.ServiceProvider.GetRequiredService<InventoryDbContext>();
        await sales.Database.MigrateAsync(cancellationToken);
        await inventory.Database.MigrateAsync(cancellationToken);
        SalesDemoSeed.Stage(sales);
        InventoryDemoSeed.Stage(inventory, 42);
        await sales.SaveChangesAsync(cancellationToken);
        await inventory.SaveChangesAsync(cancellationToken);
    }
}
