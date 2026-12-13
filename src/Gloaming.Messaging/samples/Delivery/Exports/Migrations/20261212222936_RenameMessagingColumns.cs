using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OutboxDemo.Migrations;

/// <inheritdoc />
public partial class RenameMessagingColumns : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.RenameColumn(
            name: "owner_key",
            schema: "exports",
            table: "outgoing_work",
            newName: "tenant_key"
        );
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.RenameColumn(
            name: "tenant_key",
            schema: "exports",
            table: "outgoing_work",
            newName: "owner_key"
        );
    }
}
