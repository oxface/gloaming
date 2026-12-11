using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Gloaming.Persistence.Postgres.Tests.ScaffoldedMigrations;

/// <inheritdoc />
public partial class ExemptLedgerLane : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder
            .AlterTable(name: "ledger", schema: "workspace")
            .Annotation(
                "Gloaming:TenantRowSecurity",
                "{\"column\":\"owner_id\",\"setting\":\"consumer.tenant_id\",\"columnType\":\"uuid\",\"exemptRoles\":[\"scaffolded_lane\"]}"
            )
            .OldAnnotation(
                "Gloaming:TenantRowSecurity",
                "{\"column\":\"owner_id\",\"setting\":\"consumer.tenant_id\",\"columnType\":\"uuid\"}"
            );
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder
            .AlterTable(name: "ledger", schema: "workspace")
            .Annotation(
                "Gloaming:TenantRowSecurity",
                "{\"column\":\"owner_id\",\"setting\":\"consumer.tenant_id\",\"columnType\":\"uuid\"}"
            )
            .OldAnnotation(
                "Gloaming:TenantRowSecurity",
                "{\"column\":\"owner_id\",\"setting\":\"consumer.tenant_id\",\"columnType\":\"uuid\",\"exemptRoles\":[\"scaffolded_lane\"]}"
            );
    }
}
