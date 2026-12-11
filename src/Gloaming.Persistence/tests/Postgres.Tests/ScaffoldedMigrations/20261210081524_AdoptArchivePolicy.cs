using Gloaming.Persistence.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Gloaming.Persistence.Postgres.Tests.ScaffoldedMigrations;

/// <inheritdoc />
public partial class AdoptArchivePolicy : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder
            .AlterTable(name: "archive", schema: "workspace")
            .Annotation(
                "Gloaming:TenantRowSecurity",
                "{\"column\":\"tenant_key\",\"setting\":\"consumer.tenant_id\",\"columnType\":\"text\"}"
            );
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder
            .AlterTable(name: "archive", schema: "workspace")
            .OldAnnotation(
                "Gloaming:TenantRowSecurity",
                "{\"column\":\"tenant_key\",\"setting\":\"consumer.tenant_id\",\"columnType\":\"text\"}"
            );

        // Removing the annotation drops the policy; restore the explicit helper's policy that
        // InitialSchema deployed before the adoption.
        migrationBuilder.EnableTenantRowSecurity(
            table: "archive",
            tenantColumn: "tenant_key",
            settingName: ScaffoldedDatabase.Setting,
            schema: "workspace"
        );
    }
}
