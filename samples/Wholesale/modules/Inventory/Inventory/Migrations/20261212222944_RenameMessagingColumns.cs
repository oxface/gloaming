using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Gloaming.Samples.Wholesale.Inventory.Migrations;

/// <inheritdoc />
public partial class RenameMessagingColumns : Migration
{
    // PostgreSQL carries a column rename into index predicates and check constraints, so only the
    // columns and the index whose generated name includes one change.

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.RenameColumn(
            name: "owner_key",
            schema: "inventory",
            table: "outbox_messages",
            newName: "tenant_key"
        );

        migrationBuilder.RenameColumn(
            name: "quarantined_at",
            schema: "inventory",
            table: "inbox_messages",
            newName: "dead_lettered_at"
        );

        migrationBuilder.RenameIndex(
            name: "IX_inbox_messages_subscription_key_producer_key_quarantined_at~",
            schema: "inventory",
            table: "inbox_messages",
            newName: "IX_inbox_messages_subscription_key_producer_key_dead_lettered_~"
        );
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.RenameIndex(
            name: "IX_inbox_messages_subscription_key_producer_key_dead_lettered_~",
            schema: "inventory",
            table: "inbox_messages",
            newName: "IX_inbox_messages_subscription_key_producer_key_quarantined_at~"
        );

        migrationBuilder.RenameColumn(
            name: "dead_lettered_at",
            schema: "inventory",
            table: "inbox_messages",
            newName: "quarantined_at"
        );

        migrationBuilder.RenameColumn(
            name: "tenant_key",
            schema: "inventory",
            table: "outbox_messages",
            newName: "owner_key"
        );
    }
}
