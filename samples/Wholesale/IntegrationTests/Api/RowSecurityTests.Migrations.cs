using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Sales.RowSecurity;
using Gloaming.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Api;

// Composes: Persistence RLS policies with the Sales migrations.
public sealed partial class CompositionTests
{
    // Each Sales policy set is applied from its own selected model over the ordinarily migrated
    // tables, and applying both again leaves the same policies. Only the outbox policies have a
    // migration history; reverting it removes them alone.
    [Fact]
    public async Task SalesPolicySetsApplyFromTheirModelsOverPolicyFreeMigrations()
    {
        string owner = await postgres.CreateDatabaseAsync(Token);
        var options = new DbContextOptionsBuilder<SalesDbContext>();
        SalesDatabase.Configure(options, owner);
        using (var tenancy = new TenantContextAccessor())
        await using (var sales = new SalesDbContext(options.Options, tenancy))
            await sales.Database.MigrateAsync(Token);

        // The ordinary Sales migrations deploy no policy.
        Assert.Equal("", await SalesPoliciesAsync(owner));

        await SalesRowSecurityPolicies.ApplyHttpAsync(owner, Token);
        string http = string.Join(
            ",",
            "audit_entries:gloaming_tenant",
            "command_receipts:gloaming_tenant",
            "customer_addresses:gloaming_tenant",
            "customer_order_allowances:gloaming_tenant",
            "customer_profiles:gloaming_tenant",
            "draft_order_grants:gloaming_tenant",
            "draft_order_lines:gloaming_tenant",
            "draft_orders:gloaming_tenant"
        );
        Assert.Equal(http, await SalesPoliciesAsync(owner));

        await SalesRowSecurityPolicies.ApplyReplyAsync(owner, Token);
        string both = string.Join(
            ",",
            "audit_entries:gloaming_tenant",
            "command_receipts:gloaming_tenant",
            "customer_addresses:gloaming_tenant",
            "customer_order_allowances:gloaming_tenant",
            "customer_profiles:gloaming_tenant",
            "draft_order_grants:gloaming_tenant",
            "draft_order_lines:gloaming_tenant",
            "draft_orders:gloaming_tenant",
            "inbox_messages:gloaming_tenant",
            "outbox_messages:wholesale_outbox_delivery",
            "outbox_messages:wholesale_outbox_enqueue",
            "outbox_messages:wholesale_outbox_read",
            "workflow_instances:gloaming_tenant"
        );
        Assert.Equal(both, await SalesPoliciesAsync(owner));

        await SalesRowSecurityPolicies.ApplyHttpAsync(owner, Token);
        await SalesRowSecurityPolicies.ApplyReplyAsync(owner, Token);
        Assert.Equal(both, await SalesPoliciesAsync(owner));

        await using (
            var reply = new SalesReplyPolicyDbContext(SalesReplyPolicyDbContext.Options(owner))
        )
        {
            Assert.False(reply.Database.HasPendingModelChanges());
            Assert.Equal(
                reply.Database.GetMigrations(),
                await reply.Database.GetAppliedMigrationsAsync(Token)
            );
            await reply.GetService<IMigrator>().MigrateAsync(Migration.InitialDatabase, Token);
        }

        Assert.Equal(
            string.Join(
                ",",
                http,
                "inbox_messages:gloaming_tenant",
                "workflow_instances:gloaming_tenant"
            ),
            await SalesPoliciesAsync(owner)
        );
    }

    // Every Sales table with row security enabled or forced, or with a policy, as table:policy
    // pairs. A pair ends in ":unforced" unless row security is both enabled and forced.
    private static async Task<string> SalesPoliciesAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Token);
        await using var command = new NpgsqlCommand(
            """
            SELECT coalesce(string_agg(
                c.relname || ':' || coalesce(p.polname, 'none')
                    || CASE WHEN c.relrowsecurity AND c.relforcerowsecurity THEN '' ELSE ':unforced' END,
                ',' ORDER BY c.relname, p.polname), '')
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            LEFT JOIN pg_policy p ON p.polrelid = c.oid
            WHERE n.nspname = 'sales'
                AND (c.relrowsecurity OR c.relforcerowsecurity OR p.oid IS NOT NULL)
            """,
            connection
        );
        return (string)(await command.ExecuteScalarAsync(Token))!;
    }
}
