using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Sales.RowSecurity;
using Gloaming.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Api;

public sealed partial class CompositionTests
{
    [Fact]
    public async Task SalesPolicyMigrationsKeepSeparateHistoriesAndRevertToPolicyFreeTables()
    {
        string owner = await postgres.CreateDatabaseAsync(Token);
        var options = new DbContextOptionsBuilder<SalesDbContext>();
        SalesDatabase.Configure(options, owner);
        using (var tenancy = new TenantContextAccessor())
        await using (var sales = new SalesDbContext(options.Options, tenancy))
            await sales.Database.MigrateAsync(Token);

        // The ordinary Sales migrations deploy no policy.
        Assert.Equal("", await SalesPoliciesAsync(owner));

        await SalesRowSecurityPolicies.MigrateHttpAsync(owner, Token);
        Assert.Equal(
            string.Join(
                ",",
                "audit_entries:gloaming_tenant",
                "command_receipts:gloaming_tenant",
                "customer_addresses:gloaming_tenant",
                "customer_profiles:gloaming_tenant",
                "draft_order_grants:gloaming_tenant",
                "draft_order_lines:gloaming_tenant",
                "draft_orders:gloaming_tenant"
            ),
            await SalesPoliciesAsync(owner)
        );

        await SalesRowSecurityPolicies.MigrateReplyAsync(owner, Token);
        Assert.Equal(
            string.Join(
                ",",
                "audit_entries:gloaming_tenant",
                "command_receipts:gloaming_tenant",
                "customer_addresses:gloaming_tenant",
                "customer_profiles:gloaming_tenant",
                "draft_order_grants:gloaming_tenant",
                "draft_order_lines:gloaming_tenant",
                "draft_orders:gloaming_tenant",
                "inbox_messages:gloaming_tenant",
                "outbox_messages:wholesale_outbox_delivery",
                "outbox_messages:wholesale_outbox_enqueue",
                "outbox_messages:wholesale_outbox_read",
                "workflow_instances:gloaming_tenant"
            ),
            await SalesPoliciesAsync(owner)
        );

        await using (
            var http = new SalesHttpPolicyDbContext(SalesHttpPolicyDbContext.Options(owner))
        )
        {
            Assert.False(http.Database.HasPendingModelChanges());
            Assert.Equal(
                http.Database.GetMigrations(),
                await http.Database.GetAppliedMigrationsAsync(Token)
            );
            await http.GetService<IMigrator>().MigrateAsync(Migration.InitialDatabase, Token);
        }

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

        Assert.Equal("", await SalesPoliciesAsync(owner));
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
