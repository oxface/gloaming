using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Gloaming.Persistence.Postgres.Tests.ScaffoldedMigrations;

/// <inheritdoc />
public partial class WidenNoteOwnership : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AlterColumn<string>(
            name: "Tenant Key",
            schema: "workspace",
            table: "Scaffolded Notes",
            type: "character varying(200)",
            maxLength: 200,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(64)",
            oldMaxLength: 64
        );
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AlterColumn<string>(
            name: "Tenant Key",
            schema: "workspace",
            table: "Scaffolded Notes",
            type: "character varying(64)",
            maxLength: 64,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(200)",
            oldMaxLength: 200
        );
    }
}
