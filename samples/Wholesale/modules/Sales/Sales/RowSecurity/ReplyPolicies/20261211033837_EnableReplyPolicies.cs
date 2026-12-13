using Gloaming.Persistence.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Gloaming.Samples.Wholesale.Sales.RowSecurity.ReplyPolicies;

/// <inheritdoc />
public partial class EnableReplyPolicies : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Applied history keeps literal values. Changing SalesRowSecurityPolicies.TenantSetting
        // needs a new migration that replaces these policies.
        migrationBuilder.EnableTenantRowSecurity(
            table: "workflow_instances",
            tenantColumn: "TenantKey",
            settingName: "app.tenant_key",
            schema: "sales"
        );
        migrationBuilder.EnableTenantRowSecurity(
            table: "inbox_messages",
            tenantColumn: "tenant_key",
            settingName: "app.tenant_key",
            schema: "sales"
        );

        // Queue authority differs by command: enqueue belongs to an operation tenant, while
        // restricted delivery reads and updates every tenant's queued rows.
        migrationBuilder.Sql(
            """
            ALTER TABLE sales.outbox_messages ENABLE ROW LEVEL SECURITY;
            ALTER TABLE sales.outbox_messages FORCE ROW LEVEL SECURITY;
            CREATE POLICY wholesale_outbox_enqueue ON sales.outbox_messages FOR INSERT TO PUBLIC
                WITH CHECK (tenant_key COLLATE "C" = NULLIF(current_setting('app.tenant_key', true), ''));
            CREATE POLICY wholesale_outbox_read ON sales.outbox_messages FOR SELECT TO PUBLIC
                USING (true);
            CREATE POLICY wholesale_outbox_delivery ON sales.outbox_messages FOR UPDATE TO PUBLIC
                USING (true) WITH CHECK (true);
            """
        );
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(
            """
            DROP POLICY wholesale_outbox_delivery ON sales.outbox_messages;
            DROP POLICY wholesale_outbox_read ON sales.outbox_messages;
            DROP POLICY wholesale_outbox_enqueue ON sales.outbox_messages;
            ALTER TABLE sales.outbox_messages NO FORCE ROW LEVEL SECURITY;
            ALTER TABLE sales.outbox_messages DISABLE ROW LEVEL SECURITY;
            """
        );
        migrationBuilder.DisableTenantRowSecurity(table: "inbox_messages", schema: "sales");
        migrationBuilder.DisableTenantRowSecurity(table: "workflow_instances", schema: "sales");
    }
}
