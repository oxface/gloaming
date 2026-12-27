using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Gloaming.Samples.Messaging.Exports.Migrations;

/// <inheritdoc />
public partial class InitialExports : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(name: "exports");

        migrationBuilder.CreateTable(
            name: "outgoing_work",
            schema: "exports",
            columns: table => new
            {
                message_id = table.Column<Guid>(type: "uuid", nullable: false),
                attempts = table.Column<long>(type: "bigint", nullable: false),
                available_at = table.Column<DateTimeOffset>(
                    type: "timestamp with time zone",
                    nullable: false,
                    defaultValueSql: "clock_timestamp()"
                ),
                causation_id = table.Column<string>(type: "text", nullable: true),
                correlation_id = table.Column<string>(type: "text", nullable: true),
                dead_lettered_at = table.Column<DateTimeOffset>(
                    type: "timestamp with time zone",
                    nullable: true
                ),
                dispatched_at = table.Column<DateTimeOffset>(
                    type: "timestamp with time zone",
                    nullable: true
                ),
                failure_count = table.Column<long>(
                    type: "bigint",
                    nullable: false,
                    defaultValue: 0L
                ),
                failures_since_redrive = table.Column<long>(
                    type: "bigint",
                    nullable: false,
                    defaultValue: 0L
                ),
                last_failed_at = table.Column<DateTimeOffset>(
                    type: "timestamp with time zone",
                    nullable: true
                ),
                last_failure_code = table.Column<string>(
                    type: "character varying(128)",
                    nullable: true
                ),
                last_redriven_at = table.Column<DateTimeOffset>(
                    type: "timestamp with time zone",
                    nullable: true
                ),
                lease_token = table.Column<Guid>(type: "uuid", nullable: true),
                lease_until = table.Column<DateTimeOffset>(
                    type: "timestamp with time zone",
                    nullable: true
                ),
                message_name = table.Column<string>(type: "text", nullable: false),
                payload = table.Column<string>(type: "jsonb", nullable: false),
                queued_at = table.Column<DateTimeOffset>(
                    type: "timestamp with time zone",
                    nullable: false,
                    defaultValueSql: "clock_timestamp()"
                ),
                redrive_count = table.Column<long>(
                    type: "bigint",
                    nullable: false,
                    defaultValue: 0L
                ),
                revision = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                route_key = table.Column<string>(
                    type: "character varying(256)",
                    nullable: false,
                    collation: "C"
                ),
                schema_version = table.Column<int>(type: "integer", nullable: false),
                tenant_key = table.Column<string>(type: "text", nullable: true),
                trace_parent = table.Column<string>(type: "text", nullable: true),
                trace_state = table.Column<string>(type: "text", nullable: true),
            },
            constraints: table =>
            {
                table.PrimaryKey("outgoing_work_pkey", x => x.message_id);
                table.CheckConstraint("ck_outbox_attempts", "attempts >= 0");
                table.CheckConstraint(
                    "ck_outbox_failure_metadata",
                    "(failure_count = 0 AND last_failed_at IS NULL AND last_failure_code IS NULL AND dead_lettered_at IS NULL) OR (failure_count > 0 AND last_failed_at IS NOT NULL AND last_failure_code IS NOT NULL AND length(btrim(last_failure_code)) > 0)"
                );
                table.CheckConstraint(
                    "ck_outbox_lease",
                    "(lease_token IS NULL) = (lease_until IS NULL)"
                );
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

        migrationBuilder.CreateTable(
            name: "requests",
            schema: "exports",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Pages = table.Column<int>(type: "integer", nullable: false),
                Version = table.Column<long>(type: "bigint", nullable: false),
                Submitted = table.Column<bool>(type: "boolean", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_requests", x => x.Id);
            }
        );

        migrationBuilder.CreateIndex(
            name: "outgoing_work_available_at_queued_at_message_id_idx",
            schema: "exports",
            table: "outgoing_work",
            columns: ["available_at", "queued_at", "message_id"],
            filter: "dispatched_at IS NULL AND dead_lettered_at IS NULL"
        );

        migrationBuilder.CreateIndex(
            name: "outgoing_work_route_key_dead_lettered_at_message_id_idx",
            schema: "exports",
            table: "outgoing_work",
            columns: ["route_key", "dead_lettered_at", "message_id"],
            filter: "dispatched_at IS NULL AND dead_lettered_at IS NOT NULL"
        );

        migrationBuilder.CreateIndex(
            name: "outgoing_work_route_key_dispatched_at_message_id_idx",
            schema: "exports",
            table: "outgoing_work",
            columns: ["route_key", "dispatched_at", "message_id"],
            filter: "dispatched_at IS NOT NULL"
        );
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "outgoing_work", schema: "exports");

        migrationBuilder.DropTable(name: "requests", schema: "exports");
    }
}
