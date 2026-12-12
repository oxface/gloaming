using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Gloaming.Persistence.Postgres.Tests.ScaffoldedMigrations;

/// <inheritdoc />
public partial class AddLedgerAuditorLane : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder
            .AlterTable(name: "ledger", schema: "workspace")
            .Annotation(
                "Gloaming:TenantRowSecurity",
                "{\"column\":\"owner_id\",\"setting\":\"consumer.tenant_id\",\"columnType\":\"uuid\",\"exemptRoles\":[\"scaffolded_auditor\",\"scaffolded_lane\"]}"
            )
            .OldAnnotation(
                "Gloaming:TenantRowSecurity",
                "{\"column\":\"owner_id\",\"setting\":\"consumer.tenant_id\",\"columnType\":\"uuid\",\"exemptRoles\":[\"scaffolded_lane\"]}"
            );
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder
            .AlterTable(name: "ledger", schema: "workspace")
            .Annotation(
                "Gloaming:TenantRowSecurity",
                "{\"column\":\"owner_id\",\"setting\":\"consumer.tenant_id\",\"columnType\":\"uuid\",\"exemptRoles\":[\"scaffolded_lane\"]}"
            )
            .OldAnnotation(
                "Gloaming:TenantRowSecurity",
                "{\"column\":\"owner_id\",\"setting\":\"consumer.tenant_id\",\"columnType\":\"uuid\",\"exemptRoles\":[\"scaffolded_auditor\",\"scaffolded_lane\"]}"
            );
    }
}
