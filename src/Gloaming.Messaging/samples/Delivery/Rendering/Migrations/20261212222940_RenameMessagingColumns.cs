using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InboxDemo.Migrations;

/// <inheritdoc />
public partial class RenameMessagingColumns : Migration
{
    // PostgreSQL carries a column rename into index predicates and check constraints, so only the
    // column and the index whose generated name includes it change.

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.RenameColumn(
            name: "quarantined_at",
            schema: "rendering",
            table: "incoming_work",
            newName: "dead_lettered_at"
        );

        migrationBuilder.RenameIndex(
            name: "IX_incoming_work_subscription_key_producer_key_quarantined_at_~",
            schema: "rendering",
            table: "incoming_work",
            newName: "IX_incoming_work_subscription_key_producer_key_dead_lettered_a~"
        );
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.RenameIndex(
            name: "IX_incoming_work_subscription_key_producer_key_dead_lettered_a~",
            schema: "rendering",
            table: "incoming_work",
            newName: "IX_incoming_work_subscription_key_producer_key_quarantined_at_~"
        );

        migrationBuilder.RenameColumn(
            name: "dead_lettered_at",
            schema: "rendering",
            table: "incoming_work",
            newName: "quarantined_at"
        );
    }
}
