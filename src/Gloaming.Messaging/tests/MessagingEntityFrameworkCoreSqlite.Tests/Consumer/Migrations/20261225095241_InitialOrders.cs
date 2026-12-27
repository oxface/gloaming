using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Gloaming.Messaging.EntityFrameworkCoreSqlite.Tests.Consumer.Migrations;

/// <inheritdoc />
public partial class _20261225095241_InitialOrders : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "outbox",
            columns: table => new
            {
                message_id = table.Column<string>(type: "TEXT", nullable: false),
                attempts = table.Column<long>(type: "INTEGER", nullable: false),
                available_at = table.Column<long>(
                    type: "INTEGER",
                    nullable: false,
                    defaultValueSql: "CAST(ROUND((julianday('now') - 2440587.5) * 86400000.0) AS INTEGER)"
                ),
                causation_id = table.Column<string>(type: "TEXT", nullable: true),
                correlation_id = table.Column<string>(type: "TEXT", nullable: true),
                dead_lettered_at = table.Column<long>(type: "INTEGER", nullable: true),
                dispatched_at = table.Column<long>(type: "INTEGER", nullable: true),
                failure_count = table.Column<long>(
                    type: "INTEGER",
                    nullable: false,
                    defaultValue: 0L
                ),
                failures_since_redrive = table.Column<long>(
                    type: "INTEGER",
                    nullable: false,
                    defaultValue: 0L
                ),
                last_failed_at = table.Column<long>(type: "INTEGER", nullable: true),
                last_failure_code = table.Column<string>(type: "TEXT", nullable: true),
                last_redriven_at = table.Column<long>(type: "INTEGER", nullable: true),
                lease_token = table.Column<string>(type: "TEXT", nullable: true),
                lease_until = table.Column<long>(type: "INTEGER", nullable: true),
                message_name = table.Column<string>(type: "TEXT", nullable: false),
                payload = table.Column<string>(type: "TEXT", nullable: false),
                queued_at = table.Column<long>(
                    type: "INTEGER",
                    nullable: false,
                    defaultValueSql: "CAST(ROUND((julianday('now') - 2440587.5) * 86400000.0) AS INTEGER)"
                ),
                redrive_count = table.Column<long>(
                    type: "INTEGER",
                    nullable: false,
                    defaultValue: 0L
                ),
                revision = table.Column<long>(type: "INTEGER", nullable: false, defaultValue: 0L),
                route_key = table.Column<string>(type: "TEXT", nullable: false),
                schema_version = table.Column<int>(type: "INTEGER", nullable: false),
                tenant_key = table.Column<string>(type: "TEXT", nullable: true),
                trace_parent = table.Column<string>(type: "TEXT", nullable: true),
                trace_state = table.Column<string>(type: "TEXT", nullable: true),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_outbox", x => x.message_id);
                table.CheckConstraint("ck_outbox_attempts", "attempts >= 0");
                table.CheckConstraint(
                    "ck_outbox_failure_metadata",
                    "(failure_count = 0 AND last_failed_at IS NULL AND last_failure_code IS NULL AND dead_lettered_at IS NULL) OR (failure_count > 0 AND last_failed_at IS NOT NULL AND last_failure_code IS NOT NULL AND length(trim(last_failure_code, ' ')) > 0 AND length(last_failure_code) <= 128)"
                );
                table.CheckConstraint(
                    "ck_outbox_id_format",
                    "message_id GLOB replace('hhhhhhhh-hhhh-hhhh-hhhh-hhhhhhhhhhhh', 'h', '[0-9a-f]')"
                );
                table.CheckConstraint(
                    "ck_outbox_lease",
                    "(lease_token IS NULL) = (lease_until IS NULL)"
                );
                table.CheckConstraint("ck_outbox_payload", "json_valid(payload)");
                table.CheckConstraint(
                    "ck_outbox_recovery_counts",
                    "revision >= 0 AND failure_count >= 0 AND failures_since_redrive >= 0 AND failures_since_redrive <= failure_count AND failure_count <= attempts AND redrive_count >= 0"
                );
                table.CheckConstraint(
                    "ck_outbox_recovery_state",
                    "(dispatched_at IS NULL OR dead_lettered_at IS NULL) AND ((dispatched_at IS NULL AND dead_lettered_at IS NULL) OR lease_token IS NULL)"
                );
                table.CheckConstraint(
                    "ck_outbox_redrive_metadata",
                    "(redrive_count = 0 AND last_redriven_at IS NULL) OR (redrive_count > 0 AND last_redriven_at IS NOT NULL)"
                );
                table.CheckConstraint("ck_outbox_schema", "schema_version > 0");
            }
        );

        migrationBuilder.CreateIndex(
            name: "outbox_dead_letters",
            table: "outbox",
            columns: ["route_key", "dead_lettered_at", "message_id"],
            filter: "dispatched_at IS NULL AND dead_lettered_at IS NOT NULL"
        );

        migrationBuilder.CreateIndex(
            name: "outbox_dispatched",
            table: "outbox",
            columns: ["route_key", "dispatched_at", "message_id"],
            filter: "dispatched_at IS NOT NULL"
        );

        migrationBuilder.CreateIndex(
            name: "outbox_pending",
            table: "outbox",
            columns: ["available_at", "queued_at"],
            filter: "dispatched_at IS NULL AND dead_lettered_at IS NULL"
        );
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "outbox");
    }
}
