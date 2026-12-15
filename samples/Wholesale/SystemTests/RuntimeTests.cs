using System.Net;
using System.Net.Http.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Gloaming.Samples.Wholesale.Api;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Samples.Wholesale.SystemTests;

// Composes: Persistence RLS with the Api's restricted Access and Sales logins in the AppHost graph.
// Protects: explicit setup that provisions those logins without giving the Api owner credentials,
// and the Api's liveness and readiness during a database outage.
public sealed class RuntimeTests
{
    private const string AccessPassword = "access runtime;\"quotes'and\\slashes";
    private const string SalesPassword = "sales runtime;\"quotes'and\\slashes";

    [Fact(Timeout = 180_000)]
    public async Task ExplicitSetupProvisionsRestrictedLoginsAndDatabaseOutageLeavesApiAlive()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        CancellationToken cancellation = deadline.Token;
        await using var builder = await WholesaleTestHost.CreateAsync(
            [
                "LocalDevelopment:UseDataVolume=false",
                "LocalDevelopment:UseLocalIdentityProvider=false",
            ],
            cancellation
        );
        builder.Configuration["Parameters:postgres-password"] = "disposable-topology-password";
        builder.Configuration["Parameters:access-runtime-password"] = AccessPassword;
        builder.Configuration["Parameters:sales-runtime-password"] = SalesPassword;
        builder.Configuration["Parameters:oidc-authority"] = "https://identity.test";
        builder.Configuration["Parameters:oidc-client-id"] = "inert-topology-client";
        await using var app = await builder.BuildAsync(cancellation);
        await using var evidence = new RuntimeEvidence(app, "restricted-runtime");
        await app.StartAsync(cancellation);
        await app.ResourceNotifications.WaitForResourceHealthyAsync("wholesale", cancellation);

        // Starting the graph runs neither setup nor the API, and creates nothing.
        foreach (string resource in new[] { "api", "demo-setup" })
        {
            Assert.True(app.ResourceNotifications.TryGetCurrentState(resource, out var state));
            Assert.NotEqual(KnownResourceStates.Running, state.Snapshot.State?.Text);
            Assert.NotEqual(KnownResourceStates.Finished, state.Snapshot.State?.Text);
        }

        string admin = (await app.GetConnectionStringAsync("wholesale", cancellation))!;
        await using var observer = new NpgsqlConnection(admin);
        await observer.OpenAsync(cancellation);
        await using (
            var check = new NpgsqlCommand(
                """
                SELECT to_regclass('access.users') IS NULL
                    AND to_regclass('inventory.stock_availability') IS NULL
                    AND to_regclass('sales.customer_profiles') IS NULL
                    AND NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname IN ('wholesale_access', 'wholesale_sales'))
                """,
                observer
            )
        )
            Assert.Equal(true, await check.ExecuteScalarAsync(cancellation));

        await FiniteResource.RunAsync(app, "demo-setup", cancellation);

        await using (
            var policies = new NpgsqlCommand(
                """
                SELECT ARRAY(SELECT rolname::text FROM pg_roles
                        WHERE rolname IN ('wholesale_access', 'wholesale_sales')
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
                ["wholesale_access", "wholesale_sales"],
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

        var commands = app.Services.GetRequiredService<ResourceCommandService>();
        var started = await commands.ExecuteCommandAsync(
            "api",
            KnownResourceCommands.StartCommand,
            cancellation
        );
        Assert.True(started.Success, started.Message);
        await app.ResourceNotifications.WaitForResourceHealthyAsync("api", cancellation);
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

        // The API's two logins are exactly what setup declared, and Sales sees no row without a
        // tenant setting and cannot move a row to another tenant.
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
        await using (var runtime = new NpgsqlConnection(salesSettings.ConnectionString))
        {
            await runtime.OpenAsync(cancellation);
            await using (
                var missing = new NpgsqlCommand(
                    "SELECT count(*) FROM sales.customer_profiles",
                    runtime
                )
            )
                Assert.Equal(0L, await missing.ExecuteScalarAsync(cancellation));

            await using var transaction = await runtime.BeginTransactionAsync(cancellation);
            await using (
                var setting = new NpgsqlCommand(
                    "SELECT set_config('app.tenant_key', 'wholesale-alpha', true)",
                    runtime,
                    transaction
                )
            )
                await setting.ExecuteScalarAsync(cancellation);

            await using (
                var read = new NpgsqlCommand(
                    "SELECT display_name FROM sales.customer_profiles",
                    runtime,
                    transaction
                )
            )
                Assert.Equal("Alpha Customer", await read.ExecuteScalarAsync(cancellation));

            await using var foreign = new NpgsqlCommand(
                "UPDATE sales.customer_profiles SET organization_key = 'wholesale-beta' WHERE organization_key = 'wholesale-alpha'",
                runtime,
                transaction
            );
            var rejected = await Assert.ThrowsAsync<PostgresException>(() =>
                foreign.ExecuteNonQueryAsync(cancellation)
            );
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, rejected.SqlState);
        }

        // A database outage makes the API unready without stopping it.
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
