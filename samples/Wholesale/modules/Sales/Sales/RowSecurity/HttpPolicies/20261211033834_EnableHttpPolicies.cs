using Gloaming.Persistence.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Gloaming.Samples.Wholesale.Sales.RowSecurity.HttpPolicies;

/// <inheritdoc />
public partial class EnableHttpPolicies : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Applied history keeps literal values. Changing SalesRowSecurityPolicies.TenantSetting
        // needs a new migration that replaces these policies.
        migrationBuilder.EnableTenantRowSecurity(
            table: "customer_profiles",
            tenantColumn: "organization_key",
            settingName: "app.tenant_key",
            schema: "sales"
        );
        migrationBuilder.EnableTenantRowSecurity(
            table: "customer_addresses",
            tenantColumn: "organization_key",
            settingName: "app.tenant_key",
            schema: "sales"
        );
        migrationBuilder.EnableTenantRowSecurity(
            table: "draft_orders",
            tenantColumn: "organization_key",
            settingName: "app.tenant_key",
            schema: "sales"
        );
        migrationBuilder.EnableTenantRowSecurity(
            table: "draft_order_lines",
            tenantColumn: "organization_key",
            settingName: "app.tenant_key",
            schema: "sales"
        );
        migrationBuilder.EnableTenantRowSecurity(
            table: "draft_order_grants",
            tenantColumn: "organization_key",
            settingName: "app.tenant_key",
            schema: "sales"
        );
        migrationBuilder.EnableTenantRowSecurity(
            table: "audit_entries",
            tenantColumn: "tenant_key",
            settingName: "app.tenant_key",
            schema: "sales"
        );
        migrationBuilder.EnableTenantRowSecurity(
            table: "command_receipts",
            tenantColumn: "organization_key",
            settingName: "app.tenant_key",
            schema: "sales"
        );
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DisableTenantRowSecurity(table: "command_receipts", schema: "sales");
        migrationBuilder.DisableTenantRowSecurity(table: "audit_entries", schema: "sales");
        migrationBuilder.DisableTenantRowSecurity(table: "draft_order_grants", schema: "sales");
        migrationBuilder.DisableTenantRowSecurity(table: "draft_order_lines", schema: "sales");
        migrationBuilder.DisableTenantRowSecurity(table: "draft_orders", schema: "sales");
        migrationBuilder.DisableTenantRowSecurity(table: "customer_addresses", schema: "sales");
        migrationBuilder.DisableTenantRowSecurity(table: "customer_profiles", schema: "sales");
    }
}
