using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Gloaming.Samples.Wholesale.Sales.RowSecurity.ReplyPolicies;

/// <inheritdoc />
public partial class ScopeProducerOutboxReads : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // A role with table-wide SELECT, the restricted dispatcher, still reads every tenant's
        // queued rows for its scan and its lease-fenced updates. A producer with column SELECT reads
        // only its operation tenant's rows, so the outbox guard's key read on a repeated save cannot
        // see another tenant's message_id. The subquery checks the privilege once per statement.
        migrationBuilder.Sql(
            """
            ALTER POLICY wholesale_outbox_read ON sales.outbox_messages
                USING ((SELECT has_table_privilege('sales.outbox_messages', 'SELECT'))
                    OR tenant_key COLLATE "C" = NULLIF(current_setting('app.tenant_key', true), ''));
            """
        );
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(
            "ALTER POLICY wholesale_outbox_read ON sales.outbox_messages USING (true);"
        );
    }
}
