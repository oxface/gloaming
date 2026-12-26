using System.Net;
using System.Net.Http.Json;
using Gloaming.Samples.Wholesale.Api;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Gloaming.Samples.Wholesale.Sales.DraftOrders;
using Gloaming.Tenancy;
using Gloaming.Tests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Samples.Wholesale.Tests.Api;

// Composes: Tenancy with RLS, ActorIdentity, Auditing and CommandReceipts.
// Protects: the restricted Sales HTTP login.
public sealed partial class RowSecurityTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PooledSalesConnection_AcrossOrganizations_ShowsOnlyTheAdmittedOrganizationsRows()
    {
        await using var proof = await StartRowSecurityAsync(app =>
            app.MapGet("/organizations/{organization}/rls-probe", ProbeRowSecurityAsync)
                .RequireAuthorization()
        );
        await Sql.ExecuteAsync(
            proof.OwnerConnection,
            """
            INSERT INTO sales.customer_profiles (id, organization_key, code, display_name, version)
            VALUES (gen_random_uuid(), 'wholesale-alpha ', 'TRAILING', 'Must stay hidden', 1),
                   (gen_random_uuid(), 'WHOLESALE-ALPHA', 'UPPER', 'Must stay hidden too', 1);
            """,
            Token
        );
        using var client = proof.App.SecureClient();
        int? backend = null;
        foreach (
            var (slug, tenant, name) in new[]
            {
                ("north-supply", "wholesale-alpha", "Alpha Customer"),
                ("south-supply", "wholesale-beta", "Beta Customer"),
                ("north-supply", "wholesale-alpha", "Alpha Customer"),
            }
        )
        {
            using var request = proof.App.Request(
                $"/organizations/{slug}/rls-probe",
                "https://identity.test"
            );
            using var response = await client.SendAsync(request, Token);
            response.EnsureSuccessStatusCode();
            var probe = (await response.Content.ReadFromJsonAsync<RowSecurityProbe>(Token))!;
            Assert.Equal(proof.SalesRole, probe.Role);
            Assert.Equal(tenant, probe.Tenant);
            Assert.Equal(name, probe.Profiles);
            Assert.Equal(1, probe.Drafts);
            backend ??= probe.Backend;
            Assert.Equal(backend, probe.Backend);
        }

        Assert.Equal(
            "Alpha Customer",
            (await ProfileTests.ReadProfileAsync(proof.App, client)).DisplayName
        );
        using (var own = proof.App.Request(DraftOrderTests.DraftPath(), "https://identity.test"))
        using (var response = await client.SendAsync(own, Token))
        {
            response.EnsureSuccessStatusCode();
            Assert.Equal(40, (await response.Content.ReadFromJsonAsync<DraftOrder>(Token))!.Total);
        }

        using (
            var ownList = proof.App.Request(
                "/organizations/north-supply/draft-orders?limit=1",
                "https://identity.test"
            )
        )
        using (var response = await client.SendAsync(ownList, Token))
        {
            response.EnsureSuccessStatusCode();
            var ownPage = (await response.Content.ReadFromJsonAsync<DraftOrderPage>(Token))!;
            Assert.Equal(1, ownPage.TotalCount);
            Assert.Equal(40, Assert.Single(ownPage.Items).Total);
        }
        using (
            var foreign = proof.App.Request(
                ProfileTests.ProfilePath(SalesDemoSeed.BetaCustomerId),
                "https://identity.test"
            )
        )
        using (var response = await client.SendAsync(foreign, Token))
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        using (
            var privateDraft = proof.App.Request(
                DraftOrderTests.DraftPath("south-supply"),
                "https://identity.test"
            )
        )
        using (var response = await client.SendAsync(privateDraft, Token))
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        using var list = proof.App.Request(
            "/organizations/south-supply/draft-orders?limit=1",
            "https://identity.test"
        );
        using var listResponse = await client.SendAsync(list, Token);
        listResponse.EnsureSuccessStatusCode();
        var page = (await listResponse.Content.ReadFromJsonAsync<DraftOrderPage>(Token))!;
        Assert.Equal(0, page.TotalCount);
        Assert.Empty(page.Items);
        await using var idle = new NpgsqlConnection(proof.SalesConnection);
        await idle.OpenAsync(Token);
        await using var baseline = new NpgsqlCommand(
            "SELECT NULLIF(current_setting('app.tenant_key', true), '') IS NULL",
            idle
        );
        Assert.Equal(true, await baseline.ExecuteScalarAsync(Token));
    }

    [Fact]
    public async Task SalesStatement_OutsideATransactionOrTheLoginsGrants_IsRejectedOrDenied()
    {
        await using var proof = await StartRowSecurityAsync();
        await using var scope = proof.App.Services.CreateAsyncScope();
        scope
            .ServiceProvider.GetRequiredService<ITenantContextInitializer>()
            .Initialize(TenantContext.ForTenant(new("wholesale-alpha")));
        var database = scope.ServiceProvider.GetRequiredService<SalesDbContext>();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            database.Customers.AnyAsync(Token)
        );
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var failure = await Assert.ThrowsAsync<PostgresException>(() =>
            database.Database.ExecuteSqlRawAsync(
                "DELETE FROM sales.draft_order_grants WHERE organization_key = 'wholesale-alpha'",
                Token
            )
        );
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, failure.SqlState);
    }

    [Theory]
    [InlineData("disabled-policy", true)]
    [InlineData("extra-policy", true)]
    [InlineData("restrictive-policy", true)]
    [InlineData("transport-grant", false)]
    [InlineData("outbox-grant", false)]
    [InlineData("receipt-write", false)]
    [InlineData("missing-audit-insert", false)]
    public async Task SalesLogin_WithAChangedPolicyOrPrivilege_IsRefused(
        string fault,
        bool refusedByPolicies
    )
    {
        await using var proof = await StartRowSecurityAsync();
        await Sql.ExecuteAsync(
            proof.OwnerConnection,
            fault switch
            {
                "disabled-policy" =>
                    "ALTER TABLE sales.customer_profiles DISABLE ROW LEVEL SECURITY",
                "extra-policy" => "CREATE POLICY unsafe ON sales.customer_profiles USING (true)",
                "restrictive-policy" =>
                    "CREATE POLICY unreviewed ON sales.audit_entries AS RESTRICTIVE USING (true)",
                "missing-audit-insert" =>
                    $"REVOKE INSERT ON sales.audit_entries FROM \"{proof.SalesRole}\"",
                "outbox-grant" => $"GRANT INSERT ON sales.outbox_messages TO \"{proof.SalesRole}\"",
                "receipt-write" =>
                    $"GRANT DELETE ON sales.command_receipts TO \"{proof.SalesRole}\"",
                _ => $"GRANT SELECT ON sales.inbox_messages TO \"{proof.SalesRole}\"",
            },
            Token
        );
        await AssertRefusedAsync(
            proof.AccessConnection,
            proof.SalesConnection,
            proof.InventoryConnection,
            refusedByPolicies
        );
    }

    // The API's check verifies the Sales policies first and each login's privileges after them, so
    // the policy check alone tells which of the two refused.
    private static async Task AssertRefusedAsync(
        string access,
        string sales,
        string inventory,
        bool byPolicies
    )
    {
        var policies = await Record.ExceptionAsync(() =>
            SalesRowSecurityPolicies.VerifyHttpAsync(sales, Token)
        );
        if (byPolicies)
            Assert.IsType<InvalidOperationException>(policies);
        else
            Assert.Null(policies);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ApiLogins.VerifyAsync(access, sales, inventory, Token)
        );
    }

    [Theory]
    [InlineData("access")]
    [InlineData("sales")]
    public async Task AccessOrSalesLogin_GivenTheOwnerCredential_IsRefused(string login)
    {
        await using var proof = await StartRowSecurityAsync();
        await (
            login == "access"
                ? AssertRefusedAsync(
                    proof.OwnerConnection,
                    proof.SalesConnection,
                    proof.InventoryConnection,
                    false
                )
                : AssertRefusedAsync(
                    proof.AccessConnection,
                    proof.OwnerConnection,
                    proof.InventoryConnection,
                    true
                )
        );
        using var client = proof.App.SecureClient();
        using var challenge = await client.GetAsync(DraftOrderTests.DraftPath(), Token);
        Assert.Equal(HttpStatusCode.Unauthorized, challenge.StatusCode);
        using var catalog = await client.GetAsync("/organizations/north-supply/catalog", Token);
        catalog.EnsureSuccessStatusCode();
    }

    [Theory]
    [InlineData("UPDATE ON access.audit_entries")]
    [InlineData("UPDATE (details) ON access.audit_entries")]
    [InlineData("DELETE ON access.audit_entries")]
    [InlineData("TRUNCATE ON access.audit_entries")]
    [InlineData("SELECT ON access.\"__EFMigrationsHistory\"")]
    [InlineData("SELECT (\"MigrationId\") ON access.\"__EFMigrationsHistory\"")]
    [InlineData("INSERT ON access.\"__EFMigrationsHistory\"")]
    [InlineData("UPDATE ON access.\"__EFMigrationsHistory\"")]
    [InlineData("DELETE ON access.\"__EFMigrationsHistory\"")]
    [InlineData("MAINTAIN ON access.\"__EFMigrationsHistory\"")]
    [InlineData("SELECT ON sales.customer_profiles")]
    [InlineData("SELECT ON inventory.stock_availability")]
    public async Task AccessLogin_GrantedAuditChangesMigrationHistoryOrAnotherModule_IsRefused(
        string grant
    )
    {
        await using var proof = await StartRowSecurityAsync();
        using var identifiers = new NpgsqlCommandBuilder();
        await Sql.ExecuteAsync(
            proof.OwnerConnection,
            $"GRANT {grant} TO {identifiers.QuoteIdentifier(proof.AccessRole)}",
            Token
        );

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ApiLogins.VerifyAsync(
                proof.AccessConnection,
                proof.SalesConnection,
                proof.InventoryConnection,
                Token
            )
        );
        Assert.Contains(proof.AccessRole, failure.Message);
    }

    // Each login keeps PostgreSQL's NOREPLICATION; every provisioning path creates it so.
    [Theory]
    [InlineData("access")]
    [InlineData("sales")]
    public async Task AccessOrSalesLogin_WithReplication_IsRefused(string login)
    {
        await using var proof = await StartRowSecurityAsync();
        using var identifiers = new NpgsqlCommandBuilder();
        string role = login == "access" ? proof.AccessRole : proof.SalesRole;
        await Sql.ExecuteAsync(
            proof.OwnerConnection,
            $"ALTER ROLE {identifiers.QuoteIdentifier(role)} REPLICATION",
            Token
        );

        // The library verifier certifies the Sales login's role first; RuntimeLogin covers Access.
        await AssertRefusedAsync(
            proof.AccessConnection,
            proof.SalesConnection,
            proof.InventoryConnection,
            byPolicies: login == "sales"
        );
    }

    [Fact]
    public async Task SubmissionReplay_OfAnOperationIdUsedInTwoOrganizations_ReturnsOnlyTheAdmittedOnesResult()
    {
        Guid operationId = Guid.NewGuid();
        await using var proof = await StartRowSecurityAsync();
        await SubmitForEachTenantAsync(proof.App, operationId);
        Assert.Equal(
            2,
            await Sql.CountAsync(
                proof.OwnerConnection,
                "SELECT count(*) FROM sales.command_receipts",
                Token
            )
        );
        // Each submission reserved its own draft's total from its own Organization's allowance.
        Assert.Equal(
            "wholesale-alpha:40:2,wholesale-beta:70:2",
            await Sql.ScalarAsync<string>(
                proof.OwnerConnection,
                "SELECT string_agg(organization_key || ':' || reserved || ':' || version, ',' ORDER BY organization_key) FROM sales.customer_order_allowances",
                Token
            )
        );
        await using (
            var alpha = MembershipTests.AdministrationScope(proof.App, "application-alpha")
        )
        {
            var database = alpha.ServiceProvider.GetRequiredService<SalesDbContext>();
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var repeated = Assert.IsType<DraftOrderChangeResult.Changed>(
                await alpha
                    .ServiceProvider.GetRequiredService<DraftOrderStaging>()
                    .SubmitAsync(new(DraftOrderAccessDemoSeed.OrderId, 1, operationId), Token)
            );
            Assert.True(repeated.Proposed.IsSubmitted);
            Assert.Equal(40, repeated.Proposed.Total);
            Assert.Equal(SalesDemoSeed.AlphaCustomerId, repeated.Proposed.CustomerId);
            // Intentionally omit every tenant predicate; PostgreSQL must supply the boundary.
            Assert.Equal(
                ["wholesale-alpha"],
                await database
                    .Database.SqlQueryRaw<string>(
                        "SELECT scope_key AS \"Value\" FROM sales.command_receipts"
                    )
                    .ToArrayAsync(Token)
            );
        }

        await using var runtime = new NpgsqlConnection(proof.SalesConnection);
        await runtime.OpenAsync(Token);
        await using (
            var tenantless = new NpgsqlCommand(
                "SELECT count(*) FROM sales.command_receipts",
                runtime
            )
        )
            Assert.Equal(0L, await tenantless.ExecuteScalarAsync(Token));

        foreach (
            string write in new[]
            {
                "UPDATE sales.command_receipts SET result = '{}' WHERE false",
                "DELETE FROM sales.command_receipts WHERE false",
            }
        )
        {
            await using var command = new NpgsqlCommand(write, runtime);
            var denied = await Assert.ThrowsAsync<PostgresException>(() =>
                command.ExecuteNonQueryAsync(Token)
            );
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
        }
    }

    private static async Task SubmitForEachTenantAsync(ApiHost app, Guid operationId)
    {
        foreach (
            var (tenant, user, customer, total) in new[]
            {
                ("wholesale-alpha", "application-alpha", SalesDemoSeed.AlphaCustomerId, 40),
                ("wholesale-beta", "application-beta", SalesDemoSeed.BetaCustomerId, 70),
            }
        )
        {
            await app.StageAllowanceAsync(100, tenant);
            await using var scope = MembershipTests.AdministrationScope(app, user, tenant);
            var database = scope.ServiceProvider.GetRequiredService<SalesDbContext>();
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var submitted = Assert.IsType<DraftOrderChangeResult.Changed>(
                await scope
                    .ServiceProvider.GetRequiredService<DraftOrderStaging>()
                    .SubmitAsync(new(DraftOrderAccessDemoSeed.OrderId, 1, operationId), Token)
            );
            Assert.Equal(customer, submitted.Proposed.CustomerId);
            Assert.Equal(total, submitted.Proposed.Total);
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }
    }

    private sealed record RowSecurityProbe(
        string Role,
        string Tenant,
        int Backend,
        string Profiles,
        int Drafts
    );

    private static async Task<RowSecurityProbe> ProbeRowSecurityAsync(
        SalesDbContext database,
        CancellationToken cancellationToken
    )
    {
        await using var transaction = await database.Database.BeginTransactionAsync(
            cancellationToken
        );
        // Intentionally omit every tenant predicate; PostgreSQL must supply the boundary.
        return await database
            .Database.SqlQueryRaw<RowSecurityProbe>(
                """
                SELECT current_user::text AS "Role", current_setting('app.tenant_key') AS "Tenant",
                    pg_backend_pid() AS "Backend",
                    (SELECT string_agg(display_name, ',' ORDER BY display_name) FROM sales.customer_profiles) AS "Profiles",
                    (SELECT count(*)::int FROM sales.draft_orders) AS "Drafts"
                """
            )
            .SingleAsync(cancellationToken);
    }
}
