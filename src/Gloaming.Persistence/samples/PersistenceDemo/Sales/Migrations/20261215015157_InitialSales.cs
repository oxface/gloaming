using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Gloaming.Samples.PersistenceDemo.Sales.Migrations;

/// <inheritdoc />
public partial class InitialSales : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(name: "sales");

        migrationBuilder.CreateTable(
            name: "customer_reference",
            schema: "sales",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                OrganizationKey = table.Column<string>(type: "text", nullable: false),
                Code = table.Column<string>(type: "text", nullable: false),
                DisplayName = table.Column<string>(type: "text", nullable: false),
                Version = table.Column<long>(type: "bigint", nullable: false, defaultValue: 1L),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_customer_reference", x => x.Id);
                table.UniqueConstraint("AK_customer_reference_OrganizationKey_Id", x => new
                {
                    x.OrganizationKey,
                    x.Id,
                });
            }
        );

        migrationBuilder.CreateTable(
            name: "customer_address_reference",
            schema: "sales",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                OrganizationKey = table.Column<string>(type: "text", nullable: false),
                CustomerId = table.Column<Guid>(type: "uuid", nullable: false),
                AddressLine = table.Column<string>(type: "text", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_customer_address_reference", x => x.Id);
                table.ForeignKey(
                    name: "FK_customer_address_reference_customer_tenant",
                    columns: x => new { x.OrganizationKey, x.CustomerId },
                    principalSchema: "sales",
                    principalTable: "customer_reference",
                    principalColumns: ["OrganizationKey", "Id"],
                    onDelete: ReferentialAction.Restrict
                );
            }
        );

        migrationBuilder.CreateIndex(
            name: "IX_customer_address_reference_OrganizationKey_CustomerId",
            schema: "sales",
            table: "customer_address_reference",
            columns: ["OrganizationKey", "CustomerId"]
        );

        migrationBuilder.CreateIndex(
            name: "IX_customer_reference_OrganizationKey_Code",
            schema: "sales",
            table: "customer_reference",
            columns: ["OrganizationKey", "Code"],
            unique: true
        );
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "customer_address_reference", schema: "sales");

        migrationBuilder.DropTable(name: "customer_reference", schema: "sales");
    }
}
