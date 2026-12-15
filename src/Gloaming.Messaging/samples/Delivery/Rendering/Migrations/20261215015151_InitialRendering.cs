using System;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Gloaming.Samples.Messaging.Rendering.Migrations;

/// <inheritdoc />
public partial class InitialRendering : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(name: "rendering");

        migrationBuilder.CreateTable(
            name: "incoming_work",
            schema: "rendering",
            columns: table => new
            {
                subscription_key = table.Column<string>(type: "text", nullable: false),
                producer_key = table.Column<string>(type: "text", nullable: false),
                message_id = table.Column<Guid>(type: "uuid", nullable: false),
                receipt_id = table.Column<Guid>(
                    type: "uuid",
                    nullable: false,
                    defaultValueSql: "gen_random_uuid()"
                ),
                message_name = table.Column<string>(type: "text", nullable: false),
                schema_version = table.Column<int>(type: "integer", nullable: false),
                payload = table.Column<JsonElement>(type: "jsonb", nullable: false),
                tenant_key = table.Column<string>(type: "text", nullable: true),
                correlation_id = table.Column<string>(type: "text", nullable: true),
                causation_id = table.Column<string>(type: "text", nullable: true),
                trace_parent = table.Column<string>(type: "text", nullable: true),
                trace_state = table.Column<string>(type: "text", nullable: true),
                received_at = table.Column<DateTimeOffset>(
                    type: "timestamp with time zone",
                    nullable: false,
                    defaultValueSql: "clock_timestamp()"
                ),
                available_at = table.Column<DateTimeOffset>(
                    type: "timestamp with time zone",
                    nullable: false,
                    defaultValueSql: "clock_timestamp()"
                ),
                processed_at = table.Column<DateTimeOffset>(
                    type: "timestamp with time zone",
                    nullable: true
                ),
                revision = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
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
                    maxLength: 128,
                    nullable: true
                ),
                dead_lettered_at = table.Column<DateTimeOffset>(
                    type: "timestamp with time zone",
                    nullable: true
                ),
                redrive_count = table.Column<long>(
                    type: "bigint",
                    nullable: false,
                    defaultValue: 0L
                ),
                last_redriven_at = table.Column<DateTimeOffset>(
                    type: "timestamp with time zone",
                    nullable: true
                ),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_incoming_work", x => new
                {
                    x.subscription_key,
                    x.producer_key,
                    x.message_id,
                });
                table.CheckConstraint(
                    "ck_inbox_failure_metadata",
                    "(failure_count = 0 AND last_failed_at IS NULL AND last_failure_code IS NULL AND dead_lettered_at IS NULL) OR (failure_count > 0 AND last_failed_at IS NOT NULL AND last_failure_code IS NOT NULL AND length(btrim(last_failure_code)) > 0)"
                );
                table.CheckConstraint(
                    "ck_inbox_receipt",
                    "receipt_id <> '00000000-0000-0000-0000-000000000000'::uuid"
                );
                table.CheckConstraint(
                    "ck_inbox_recovery_counts",
                    "revision >= 0 AND failure_count >= 0 AND failures_since_redrive >= 0 AND failures_since_redrive <= failure_count AND redrive_count >= 0"
                );
                table.CheckConstraint(
                    "ck_inbox_recovery_state",
                    "processed_at IS NULL OR dead_lettered_at IS NULL"
                );
                table.CheckConstraint(
                    "ck_inbox_redrive_metadata",
                    "(redrive_count = 0 AND last_redriven_at IS NULL) OR (redrive_count > 0 AND last_redriven_at IS NOT NULL)"
                );
                table.CheckConstraint("ck_inbox_schema", "schema_version > 0");
            }
        );

        migrationBuilder.CreateTable(
            name: "jobs",
            schema: "rendering",
            columns: table => new
            {
                ExportRequestId = table.Column<Guid>(type: "uuid", nullable: false),
                Pages = table.Column<int>(type: "integer", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_jobs", x => x.ExportRequestId);
                table.CheckConstraint("ck_job_pages", "\"Pages\" > 0");
            }
        );

        migrationBuilder.CreateIndex(
            name: "IX_incoming_work_subscription_key_available_at_received_at",
            schema: "rendering",
            table: "incoming_work",
            columns: ["subscription_key", "available_at", "received_at"],
            filter: "processed_at IS NULL AND dead_lettered_at IS NULL"
        );

        migrationBuilder.CreateIndex(
            name: "IX_incoming_work_subscription_key_producer_key_dead_lettered_a~",
            schema: "rendering",
            table: "incoming_work",
            columns: ["subscription_key", "producer_key", "dead_lettered_at", "message_id"],
            filter: "processed_at IS NULL AND dead_lettered_at IS NOT NULL"
        );

        migrationBuilder.CreateIndex(
            name: "IX_incoming_work_subscription_key_producer_key_processed_at_me~",
            schema: "rendering",
            table: "incoming_work",
            columns: ["subscription_key", "producer_key", "processed_at", "message_id"],
            filter: "processed_at IS NOT NULL AND dead_lettered_at IS NULL"
        );
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "incoming_work", schema: "rendering");

        migrationBuilder.DropTable(name: "jobs", schema: "rendering");
    }
}
