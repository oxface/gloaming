using System.Net;
using System.Net.Http.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Gloaming.Samples.Wholesale.Api;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Samples.Wholesale.SystemTests;

// Composes: Persistence RLS with the Api's restricted Access and Sales connections.
// Protects: provisioning through explicit setup, without giving the Api owner credentials.
public sealed class RowSecurityRuntimeTests
{
    private const string AccessPassword = "access runtime;\"quotes'and\\slashes";
    private const string SalesPassword = "sales runtime;\"quotes'and\\slashes";

    [Fact(Timeout = 180_000)]
    public async Task ExplicitRlsSetupCreatesRestrictedRuntimeAndStartsApiWithoutOwnerCredentials()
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
                "LocalDevelopment:UseSalesRowSecurity=true",
            ],
            cancellation
        );
        builder.Configuration["Parameters:postgres-password"] = "a27-disposable-admin-password";
        builder.Configuration["Parameters:access-runtime-password"] = AccessPassword;
        builder.Configuration["Parameters:sales-runtime-password"] = SalesPassword;
        builder.Configuration["Parameters:oidc-authority"] = "https://identity.test";
        builder.Configuration["Parameters:oidc-client-id"] = "inert-a27-client";
        await using var app = await builder.BuildAsync(cancellation);
        await using var evidence = new RuntimeEvidence(app, "row-security-runtime");
        await app.StartAsync(cancellation);
        await app.ResourceNotifications.WaitForResourceHealthyAsync("wholesale", cancellation);
        Assert.True(app.ResourceNotifications.TryGetCurrentState("api", out var api));
        Assert.NotEqual(KnownResourceStates.Running, api.Snapshot.State?.Text);
        string admin = (await app.GetConnectionStringAsync("wholesale", cancellation))!;
        await using var observer = new NpgsqlConnection(admin);
        await observer.OpenAsync(cancellation);
        await using (
            var check = new NpgsqlCommand(
                "SELECT to_regclass('sales.customer_profiles') IS NULL AND NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname IN ('wholesale_access', 'wholesale_sales'))",
                observer
            )
        )
            Assert.Equal(true, await check.ExecuteScalarAsync(cancellation));

        await FiniteResource.RunAsync(app, "demo-setup", cancellation);

        await using (
            var policies = new NpgsqlCommand(
                """
                SELECT ARRAY(SELECT rolname::text FROM pg_roles
                        WHERE rolname IN ('wholesale_access', 'wholesale_sales') ORDER BY rolname),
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
        await SalesHttpRowSecurity.VerifyRuntimeAsync(
            salesSettings.ConnectionString,
            accessSettings.ConnectionString,
            cancellation
        );
        await using (var accessConnection = new NpgsqlConnection(accessSettings.ConnectionString))
        {
            await accessConnection.OpenAsync(cancellation);
            await using var deniedSchema = new NpgsqlCommand(
                "SELECT NOT has_schema_privilege(current_user, 'sales', 'USAGE')",
                accessConnection
            );
            Assert.Equal(true, await deniedSchema.ExecuteScalarAsync(cancellation));

            (string Table, string[] WritableColumns)[] admission =
            [
                ("access.external_identities", []),
                ("access.organizations", ["id"]),
                ("access.memberships", ["revision", "status"]),
            ];
            foreach (var (table, writableColumns) in admission)
            {
                await using var privileges = new NpgsqlCommand(
                    """
                    SELECT has_table_privilege(current_user, @table, 'SELECT'),
                        has_table_privilege(current_user, @table, 'UPDATE'),
                        ARRAY(SELECT attname::text FROM pg_attribute
                            WHERE attrelid = CAST(@table AS regclass) AND attnum > 0 AND NOT attisdropped
                                AND has_column_privilege(current_user, attrelid, attnum, 'UPDATE')
                            ORDER BY attname)
                    """,
                    accessConnection
                );
                privileges.Parameters.AddWithValue("table", table);
                await using var reader = await privileges.ExecuteReaderAsync(cancellation);
                Assert.True(await reader.ReadAsync(cancellation));
                Assert.True(reader.GetBoolean(0), $"Missing table SELECT on {table}.");
                Assert.False(reader.GetBoolean(1), $"Unexpected table UPDATE on {table}.");
                Assert.Equal<string>(writableColumns, reader.GetFieldValue<string[]>(2));
            }

            await using var auditPrivileges = new NpgsqlCommand(
                """
                SELECT has_table_privilege(current_user, 'access.audit_entries', 'INSERT')
                    AND has_table_privilege(current_user, 'access.audit_entries', 'SELECT')
                """,
                accessConnection
            );
            Assert.Equal(true, await auditPrivileges.ExecuteScalarAsync(cancellation));

            foreach (string table in new[] { "access.users", "access.\"__EFMigrationsHistory\"" })
            {
                await using var privileges = new NpgsqlCommand(
                    """
                    SELECT has_table_privilege(current_user, @table,
                            'SELECT,INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER,MAINTAIN')
                        OR has_any_column_privilege(current_user, @table, 'SELECT,INSERT,UPDATE,REFERENCES')
                    """,
                    accessConnection
                );
                privileges.Parameters.AddWithValue("table", table);
                Assert.False(
                    (bool)(await privileges.ExecuteScalarAsync(cancellation))!,
                    $"Unexpected table or column privileges on {table}."
                );
            }

            foreach (
                string sql in new[]
                {
                    "UPDATE access.audit_entries SET details = details WHERE FALSE",
                    "DELETE FROM access.audit_entries WHERE FALSE",
                    "SELECT * FROM access.\"__EFMigrationsHistory\" WHERE FALSE",
                }
            )
            {
                await using var forbidden = new NpgsqlCommand(sql, accessConnection);
                var denied = await Assert.ThrowsAsync<PostgresException>(() =>
                    forbidden.ExecuteNonQueryAsync(cancellation)
                );
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
            }
        }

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
    }
}
