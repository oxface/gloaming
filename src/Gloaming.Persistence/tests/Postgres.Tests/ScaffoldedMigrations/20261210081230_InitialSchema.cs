using System;
using Gloaming.Persistence.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Gloaming.Persistence.Postgres.Tests.ScaffoldedMigrations;

/// <inheritdoc />
public partial class InitialSchema : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(name: "workspace");

        migrationBuilder.CreateTable(
            name: "archive",
            schema: "workspace",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                tenant_key = table.Column<string>(type: "text", nullable: false),
                Body = table.Column<string>(type: "text", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_archive", x => x.Id);
            }
        );

        migrationBuilder
            .CreateTable(
                name: "audit",
                schema: "workspace",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_key = table.Column<string>(type: "text", nullable: true),
                    Action = table.Column<string>(type: "text", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_audit", x => x.Id);
                }
            )
            .Annotation(
                "Gloaming:TenantRowSecurity",
                "{\"column\":\"tenant_key\",\"setting\":\"consumer.tenant_id\",\"columnType\":\"text\"}"
            );

        migrationBuilder.CreateTable(
            name: "categories",
            schema: "workspace",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "text", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_categories", x => x.Id);
            }
        );

        migrationBuilder
            .CreateTable(
                name: "ledger",
                schema: "workspace",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    owner_id = table.Column<Guid>(type: "uuid", nullable: false),
                    Amount = table.Column<decimal>(type: "numeric", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ledger", x => x.Id);
                }
            )
            .Annotation(
                "Gloaming:TenantRowSecurity",
                "{\"column\":\"owner_id\",\"setting\":\"consumer.tenant_id\",\"columnType\":\"uuid\"}"
            );

        migrationBuilder
            .CreateTable(
                name: "Scaffolded Notes",
                schema: "workspace",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantKey = table.Column<string>(
                        name: "Tenant Key",
                        type: "character varying(64)",
                        maxLength: 64,
                        nullable: false
                    ),
                    Body = table.Column<string>(type: "text", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Scaffolded Notes", x => x.Id);
                }
            )
            .Annotation(
                "Gloaming:TenantRowSecurity",
                "{\"column\":\"Tenant Key\",\"setting\":\"consumer.tenant_id\",\"columnType\":\"text\"}"
            );

        // Hand-written before the model selected archive; AdoptArchivePolicy hands it to the
        // scaffolding.
        migrationBuilder.EnableTenantRowSecurity(
            table: "archive",
            tenantColumn: "tenant_key",
            settingName: ScaffoldedDatabase.Setting,
            schema: "workspace"
        );
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "archive", schema: "workspace");

        migrationBuilder.DropTable(name: "audit", schema: "workspace");

        migrationBuilder.DropTable(name: "categories", schema: "workspace");

        migrationBuilder.DropTable(name: "ledger", schema: "workspace");

        migrationBuilder.DropTable(name: "Scaffolded Notes", schema: "workspace");
    }
}
