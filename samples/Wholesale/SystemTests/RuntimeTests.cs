using System.Net;
using System.Net.Http.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Gloaming.Samples.Wholesale.Api;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Samples.Wholesale.SystemTests;

// Composes: Persistence RLS with the Api's three restricted logins in the AppHost graph.
// Protects: a separate finite setup that provisions those logins without giving the Api owner
// credentials, the start order on an empty database, and the Api's liveness and readiness during a
// database outage.
public sealed class RuntimeTests
{
    private const string AccessPassword = "access runtime;\"quotes'and\\slashes";
    private const string SalesPassword = "sales runtime;\"quotes'and\\slashes";
    private const string InventoryPassword = "inventory runtime;\"quotes'and\\slashes";

    [Fact(Timeout = 180_000)]
    public async Task ExplicitSetupProvisionsRestrictedLoginsAndDatabaseOutageLeavesApiAlive()
    {
        CancellationToken cancellation = TestContext.Current.CancellationToken;
        await using var builder = await WholesaleTestHost.CreateAsync(
            ["LocalDevelopment:UseDataVolume=false"],
            cancellation
        );
        builder.Configuration["Parameters:postgres-password"] = "disposable-topology-password";
        builder.Configuration["Parameters:access-runtime-password"] = AccessPassword;
        builder.Configuration["Parameters:sales-runtime-password"] = SalesPassword;
        builder.Configuration["Parameters:inventory-runtime-password"] = InventoryPassword;
        builder.Configuration["Parameters:demo-user-password"] =
            "disposable-topology-user-password";
        await using var app = await builder.BuildAsync(cancellation);
        await using var evidence = new RuntimeEvidence(app, "restricted-runtime");
        await app.StartAsync(cancellation);
        await app.ResourceNotifications.WaitForResourceHealthyAsync("wholesale", cancellation);

        // Starting the graph runs setup to completion, then the API.
        await app.ResourceNotifications.WaitForResourceHealthyAsync("api", cancellation);

        string admin = (await app.GetConnectionStringAsync("wholesale", cancellation))!;
        await using var observer = new NpgsqlConnection(admin);
        await observer.OpenAsync(cancellation);
        await using (
            var policies = new NpgsqlCommand(
                """
                SELECT ARRAY(SELECT rolname::text FROM pg_roles
                        WHERE rolname IN ('wholesale_access', 'wholesale_inventory', 'wholesale_sales')
                            AND NOT rolsuper AND NOT rolbypassrls ORDER BY rolname),
                    ARRAY(SELECT c.relname::text FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                        WHERE n.nspname = 'sales' AND c.relrowsecurity AND c.relforcerowsecurity
                        ORDER BY c.relname)
                """,
                observer
            )
        )
        {
            await using var reader = await policies.ExecuteReaderAsync(cancellation);
            Assert.True(await reader.ReadAsync(cancellation));
            Assert.Equal<string>(
                ["wholesale_access", "wholesale_inventory", "wholesale_sales"],
                reader.GetFieldValue<string[]>(0)
            );
            Assert.Equal<string>(
                [
                    "audit_entries",
                    "command_receipts",
                    "customer_addresses",
                    "customer_order_allowances",
                    "customer_profiles",
                    "draft_order_grants",
                    "draft_order_lines",
                    "draft_orders",
                ],
                reader.GetFieldValue<string[]>(1)
            );
        }

        using var client = app.CreateHttpClient("api", "http");
        foreach (var (slug, expected) in new[] { ("north-supply", 42), ("south-supply", 7) })
            Assert.Equal(
                expected,
                (
                    await client.GetFromJsonAsync<CatalogResponse>(
                        $"/organizations/{slug}/catalog",
                        cancellation
                    )
                )!
                    .Stock
                    .AvailableQuantity
            );

        using var challenge = await client.GetAsync(
            "/organizations/north-supply/draft-orders",
            cancellation
        );
        Assert.Equal(HttpStatusCode.Unauthorized, challenge.StatusCode);

        // The API's logins and the Sales policies are exactly what setup declared.
        var salesSettings = new NpgsqlConnectionStringBuilder(
            (await app.GetConnectionStringAsync("sales-runtime", cancellation))!
        )
        {
            Password = SalesPassword,
        };
        var accessSettings = new NpgsqlConnectionStringBuilder(
            (await app.GetConnectionStringAsync("access-runtime", cancellation))!
        )
        {
            Password = AccessPassword,
        };
        await ApiLogins.VerifyAsync(
            accessSettings.ConnectionString,
            salesSettings.ConnectionString,
            cancellation
        );
        var inventorySettings = new NpgsqlConnectionStringBuilder(
            (await app.GetConnectionStringAsync("inventory-runtime", cancellation))!
        )
        {
            Password = InventoryPassword,
        };
        await ApiLogins.VerifyInventoryAsync(inventorySettings.ConnectionString, cancellation);

        // A database outage makes the API unready without stopping it.
        var commands = app.Services.GetRequiredService<ResourceCommandService>();
        var stopped = await commands.ExecuteCommandAsync(
            "postgres",
            KnownResourceCommands.StopCommand,
            cancellation
        );
        Assert.True(stopped.Success, stopped.Message);
        await app.ResourceNotifications.WaitForResourceAsync(
            "postgres",
            KnownResourceStates.Exited,
            cancellation
        );
        using var unready = await client.GetAsync("/health/ready", cancellation);
        using var alive = await client.GetAsync("/health/live", cancellation);
        using var failedRead = await client.GetAsync(
            "/organizations/north-supply/catalog",
            cancellation
        );
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unready.StatusCode);
        Assert.Equal(HttpStatusCode.OK, alive.StatusCode);
        Assert.Equal(HttpStatusCode.InternalServerError, failedRead.StatusCode);
    }
}
