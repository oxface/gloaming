using System.Net.Http.Json;
using Gloaming.Samples.Wholesale.Access.Persistence;
using Gloaming.Samples.Wholesale.Api;
using Gloaming.Samples.Wholesale.Inventory;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Tenancy;
using Gloaming.Tests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Samples.Wholesale.Tests.Api;

// Composes: Tenancy and the EntityFrameworkCore save coordinator.
// Protects: Sales profile schema rules.
public sealed class ProfilePersistenceTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SalesMigration_AfterAccessAndInventory_KeepsTheirRowsAndMigrationHistories()
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        // Apply/seed the prior modules before Sales exists; applying it cannot replace their histories.
        await using var accessServices = new ServiceCollection()
            .AddAccessDatabase(connection)
            .BuildServiceProvider(validateScopes: true);
        await using var accessScope = accessServices.CreateAsyncScope();
        var access = accessScope.ServiceProvider.GetRequiredService<AccessDbContext>();
        await access.Database.MigrateAsync(Token);
        Gloaming.Samples.Wholesale.Access.AccessDemoSeed.Stage(access);
        await access.SaveChangesAsync(Token);
        using var tenant = new TenantContextAccessor();
        tenant.Initialize(TenantContext.ForTenant(new TenantId("wholesale-alpha")));
        var inventoryOptions = new DbContextOptionsBuilder<InventoryDbContext>();
        InventoryDatabase.Configure(inventoryOptions, connection);
        await using var inventory = new InventoryDbContext(inventoryOptions.Options, tenant);
        await inventory.Database.MigrateAsync(Token);
        InventoryDemoSeed.Stage(inventory, 42);
        await inventory.SaveChangesAsync(Token);
        string[] accessHistory = (await access.Database.GetAppliedMigrationsAsync(Token)).ToArray();
        string[] inventoryHistory = (
            await inventory.Database.GetAppliedMigrationsAsync(Token)
        ).ToArray();
        var salesOptions = new DbContextOptionsBuilder<SalesDbContext>();
        SalesDatabase.Configure(salesOptions, connection);
        await using var sales = new SalesDbContext(salesOptions.Options, tenant);
        await sales.Database.MigrateAsync(Token);
        Assert.False(sales.Database.HasPendingModelChanges());
        Assert.Equal(
            sales.Database.GetMigrations(),
            await sales.Database.GetAppliedMigrationsAsync(Token)
        );
        Assert.Equal(accessHistory, await access.Database.GetAppliedMigrationsAsync(Token));
        Assert.Equal(inventoryHistory, await inventory.Database.GetAppliedMigrationsAsync(Token));
        await using var app = await ApiHost.StartAsync(
            postgres,
            logins: await ApiHostLogins.CreateAsync(postgres, connection),
            initialize: false
        );
        using var client = app.SecureClient();
        using var request = app.Request(
            "/organizations/north-supply/identity",
            "https://identity.test"
        );
        using var response = await client.SendAsync(request, Token);
        response.EnsureSuccessStatusCode();
        Assert.Equal(
            "application-alpha",
            (await response.Content.ReadFromJsonAsync<TenantIdentityResponse>(Token))!.ActorId
        );
        Assert.Equal(
            42,
            (
                await client.GetFromJsonAsync<CatalogResponse>(
                    "/organizations/north-supply/catalog",
                    Token
                )
            )!
                .Stock
                .AvailableQuantity
        );
    }

    [Fact]
    public async Task SalesRows_WithAForeignParentZeroVersionOrUsedCode_AreRejectedByTheDatabase()
    {
        await using var app = await ApiHost.StartAsync(postgres);
        foreach (
            var (sql, state) in new[]
            {
                (
                    "UPDATE sales.customer_addresses SET customer_id = '10000000-0000-0000-0000-000000000002' WHERE organization_key = 'wholesale-alpha'",
                    PostgresErrorCodes.ForeignKeyViolation
                ),
                (
                    "UPDATE sales.customer_profiles SET version = 0 WHERE organization_key = 'wholesale-alpha'",
                    PostgresErrorCodes.CheckViolation
                ),
                (
                    "INSERT INTO sales.customer_profiles (id, organization_key, code, display_name, version) VALUES (gen_random_uuid(), 'wholesale-alpha', 'DEMO-CUSTOMER', 'Duplicate', 1)",
                    PostgresErrorCodes.UniqueViolation
                ),
            }
        )
        {
            var failure = await Record.ExceptionAsync(() => app.ExecuteAsync(sql));
            Assert.Equal((sql, state), (sql, (failure as PostgresException)?.SqlState));
        }

        using var client = app.SecureClient();
        Assert.Equal(
            "Alpha Customer",
            (await ProfileTests.ReadProfileAsync(app, client)).DisplayName
        );
    }
}
