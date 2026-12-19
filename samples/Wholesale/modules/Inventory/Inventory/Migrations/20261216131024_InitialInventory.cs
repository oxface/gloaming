using System;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Gloaming.Samples.Wholesale.Inventory.Migrations;

/// <inheritdoc />
public partial class InitialInventory : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(name: "inventory");

        // Gloaming.Messaging.Postgres: PostgresMessagingSchema.CreateInboxTableSql(InventoryDbContext.Inbox).
        migrationBuilder.Sql(
            """
            CREATE TABLE "inventory"."inbox_messages" (
                subscription_key text NOT NULL,
                producer_key text NOT NULL,
                message_id uuid NOT NULL,
                receipt_id uuid NOT NULL DEFAULT gen_random_uuid(),
                message_name text NOT NULL,
                schema_version integer NOT NULL,
                payload jsonb NOT NULL,
                tenant_key text,
                correlation_id text,
                causation_id text,
                trace_parent text,
                trace_state text,
                received_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
                available_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
                processed_at timestamp with time zone,
                revision bigint NOT NULL DEFAULT 0,
                failure_count bigint NOT NULL DEFAULT 0,
                failures_since_redrive bigint NOT NULL DEFAULT 0,
                last_failed_at timestamp with time zone,
                last_failure_code character varying(128),
                dead_lettered_at timestamp with time zone,
                redrive_count bigint NOT NULL DEFAULT 0,
                last_redriven_at timestamp with time zone,
                PRIMARY KEY (subscription_key, producer_key, message_id),
                CONSTRAINT ck_inbox_failure_metadata CHECK ((failure_count = 0 AND last_failed_at IS NULL AND last_failure_code IS NULL AND dead_lettered_at IS NULL) OR (failure_count > 0 AND last_failed_at IS NOT NULL AND last_failure_code IS NOT NULL AND length(btrim(last_failure_code)) > 0)),
                CONSTRAINT ck_inbox_receipt CHECK (receipt_id <> '00000000-0000-0000-0000-000000000000'::uuid),
                CONSTRAINT ck_inbox_recovery_counts CHECK (revision >= 0 AND failure_count >= 0 AND failures_since_redrive >= 0 AND failures_since_redrive <= failure_count AND redrive_count >= 0),
                CONSTRAINT ck_inbox_recovery_state CHECK (processed_at IS NULL OR dead_lettered_at IS NULL),
                CONSTRAINT ck_inbox_redrive_metadata CHECK ((redrive_count = 0 AND last_redriven_at IS NULL) OR (redrive_count > 0 AND last_redriven_at IS NOT NULL)),
                CONSTRAINT ck_inbox_schema CHECK (schema_version > 0)
            );
            CREATE INDEX ON "inventory"."inbox_messages" (subscription_key, available_at, received_at) WHERE processed_at IS NULL AND dead_lettered_at IS NULL;
            CREATE INDEX ON "inventory"."inbox_messages" (subscription_key, producer_key, dead_lettered_at, message_id) WHERE processed_at IS NULL AND dead_lettered_at IS NOT NULL;
            CREATE INDEX ON "inventory"."inbox_messages" (subscription_key, producer_key, processed_at, message_id) WHERE processed_at IS NOT NULL AND dead_lettered_at IS NULL;
            """
        );

        // Gloaming.Messaging.Postgres: PostgresMessagingSchema.CreateOutboxTableSql(InventoryDbContext.Outbox).
        migrationBuilder.Sql(
            """
            CREATE TABLE "inventory"."outbox_messages" (
                message_id uuid NOT NULL,
                destination text NOT NULL,
                message_name text NOT NULL,
                schema_version integer NOT NULL,
                payload jsonb NOT NULL,
                tenant_key text,
                correlation_id text,
                causation_id text,
                trace_parent text,
                trace_state text,
                queued_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
                available_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
                dispatched_at timestamp with time zone,
                lease_token uuid,
                lease_until timestamp with time zone,
                attempts bigint NOT NULL,
                revision bigint NOT NULL DEFAULT 0,
                failure_count bigint NOT NULL DEFAULT 0,
                failures_since_redrive bigint NOT NULL DEFAULT 0,
                last_failed_at timestamp with time zone,
                last_failure_code character varying(128),
                dead_lettered_at timestamp with time zone,
                redrive_count bigint NOT NULL DEFAULT 0,
                last_redriven_at timestamp with time zone,
                PRIMARY KEY (message_id),
                CONSTRAINT ck_outbox_attempts CHECK (attempts >= 0),
                CONSTRAINT ck_outbox_failure_metadata CHECK ((failure_count = 0 AND last_failed_at IS NULL AND last_failure_code IS NULL AND dead_lettered_at IS NULL) OR (failure_count > 0 AND last_failed_at IS NOT NULL AND last_failure_code IS NOT NULL AND length(btrim(last_failure_code)) > 0)),
                CONSTRAINT ck_outbox_lease CHECK ((lease_token IS NULL) = (lease_until IS NULL)),
                CONSTRAINT ck_outbox_recovery_counts CHECK (revision >= 0 AND failure_count >= 0 AND failures_since_redrive >= 0 AND failures_since_redrive <= failure_count AND failure_count <= attempts AND redrive_count >= 0),
                CONSTRAINT ck_outbox_recovery_state CHECK ((dispatched_at IS NULL OR dead_lettered_at IS NULL) AND ((dispatched_at IS NULL AND dead_lettered_at IS NULL) OR lease_token IS NULL)),
                CONSTRAINT ck_outbox_redrive_metadata CHECK ((redrive_count = 0 AND last_redriven_at IS NULL) OR (redrive_count > 0 AND last_redriven_at IS NOT NULL)),
                CONSTRAINT ck_outbox_schema CHECK (schema_version > 0)
            );
            CREATE INDEX ON "inventory"."outbox_messages" (available_at, lease_until, message_id) WHERE dispatched_at IS NULL AND dead_lettered_at IS NULL;
            CREATE INDEX ON "inventory"."outbox_messages" (destination, dead_lettered_at, message_id) WHERE dispatched_at IS NULL AND dead_lettered_at IS NOT NULL;
            CREATE INDEX ON "inventory"."outbox_messages" (destination, dispatched_at, message_id) WHERE dispatched_at IS NOT NULL;
            """
        );

        // Every inventory message belongs to an Organization.
        migrationBuilder.Sql(
            """
            ALTER TABLE "inventory"."inbox_messages" ALTER COLUMN tenant_key SET NOT NULL;
            ALTER TABLE "inventory"."outbox_messages" ALTER COLUMN tenant_key SET NOT NULL;
            """
        );

        migrationBuilder.CreateTable(
            name: "audit_entries",
            schema: "inventory",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                occurred_at = table.Column<DateTimeOffset>(
                    type: "timestamp with time zone",
                    nullable: false
                ),
                actor_kind = table.Column<int>(type: "integer", nullable: false),
                actor_key = table.Column<string>(type: "text", nullable: true),
                initiator_kind = table.Column<int>(type: "integer", nullable: true),
                initiator_key = table.Column<string>(type: "text", nullable: true),
                source = table.Column<string>(type: "text", nullable: false),
                action = table.Column<string>(type: "text", nullable: false),
                subject_type = table.Column<string>(type: "text", nullable: false),
                subject_key = table.Column<string>(type: "text", nullable: true),
                outcome = table.Column<string>(type: "text", nullable: false),
                schema_version = table.Column<int>(type: "integer", nullable: false),
                details = table.Column<JsonElement>(type: "jsonb", nullable: false),
                reason_code = table.Column<string>(type: "text", nullable: true),
                tenant_key = table.Column<string>(type: "text", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_audit_entries", x => x.id);
            }
        );

        migrationBuilder.CreateTable(
            name: "event_streams",
            schema: "inventory",
            columns: table => new
            {
                organization_key = table.Column<string>(
                    type: "character varying(256)",
                    maxLength: 256,
                    nullable: false
                ),
                id = table.Column<Guid>(type: "uuid", nullable: false),
                stream_type = table.Column<string>(
                    type: "character varying(100)",
                    maxLength: 100,
                    nullable: false
                ),
                version = table.Column<long>(type: "bigint", nullable: false),
                concurrency_stamp = table.Column<Guid>(type: "uuid", nullable: false),
                created_at = table.Column<DateTimeOffset>(
                    type: "timestamp with time zone",
                    nullable: false
                ),
                updated_at = table.Column<DateTimeOffset>(
                    type: "timestamp with time zone",
                    nullable: false
                ),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_event_streams", x => new { x.organization_key, x.id });
                table.CheckConstraint("ck_event_streams_version", "version >= 1");
            }
        );

        migrationBuilder.CreateTable(
            name: "stock_availability",
            schema: "inventory",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                organization_key = table.Column<string>(
                    type: "character varying(256)",
                    maxLength: 256,
                    nullable: false
                ),
                sku = table.Column<string>(
                    type: "character varying(128)",
                    maxLength: 128,
                    nullable: false
                ),
                available_quantity = table.Column<int>(type: "integer", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_stock_availability", x => x.id);
            }
        );

        migrationBuilder.CreateTable(
            name: "stock_reservations",
            schema: "inventory",
            columns: table => new
            {
                OrganizationKey = table.Column<string>(
                    type: "character varying(256)",
                    maxLength: 256,
                    nullable: false
                ),
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                StockPositionId = table.Column<Guid>(type: "uuid", nullable: false),
                ExpectedVersion = table.Column<long>(type: "bigint", nullable: false),
                Quantity = table.Column<decimal>(type: "numeric", nullable: false),
                Decision = table.Column<int>(type: "integer", nullable: false),
                Released = table.Column<bool>(type: "boolean", nullable: false),
                Version = table.Column<long>(type: "bigint", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_stock_reservations", x => new { x.OrganizationKey, x.Id });
                table.CheckConstraint(
                    "valid_reservation",
                    "\"Quantity\" > 0 AND \"ExpectedVersion\" >= 1 AND \"Version\" >= 1 AND \"Decision\" BETWEEN 1 AND 4 AND (NOT \"Released\" OR \"Decision\" = 1)"
                );
            }
        );

        migrationBuilder.CreateTable(
            name: "events",
            schema: "inventory",
            columns: table => new
            {
                organization_key = table.Column<string>(
                    type: "character varying(256)",
                    maxLength: 256,
                    nullable: false
                ),
                event_id = table.Column<Guid>(type: "uuid", nullable: false),
                stream_id = table.Column<Guid>(type: "uuid", nullable: false),
                stream_version = table.Column<long>(type: "bigint", nullable: false),
                event_name = table.Column<string>(
                    type: "character varying(200)",
                    maxLength: 200,
                    nullable: false
                ),
                schema_version = table.Column<int>(type: "integer", nullable: false),
                recorded_at = table.Column<DateTimeOffset>(
                    type: "timestamp with time zone",
                    nullable: false
                ),
                payload = table.Column<JsonElement>(type: "jsonb", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_events", x => new { x.organization_key, x.event_id });
                table.CheckConstraint("ck_events_schema_version", "schema_version >= 1");
                table.CheckConstraint("ck_events_stream_version", "stream_version >= 1");
                table.ForeignKey(
                    name: "FK_events_event_streams_organization_key_stream_id",
                    columns: x => new { x.organization_key, x.stream_id },
                    principalSchema: "inventory",
                    principalTable: "event_streams",
                    principalColumns: ["organization_key", "id"],
                    onDelete: ReferentialAction.Restrict
                );
            }
        );

        migrationBuilder.CreateTable(
            name: "stock_position_current",
            schema: "inventory",
            columns: table => new
            {
                organization_key = table.Column<string>(
                    type: "character varying(256)",
                    maxLength: 256,
                    nullable: false
                ),
                stream_id = table.Column<Guid>(type: "uuid", nullable: false),
                version = table.Column<long>(type: "bigint", nullable: false),
                recorded_at = table.Column<DateTimeOffset>(
                    type: "timestamp with time zone",
                    nullable: false
                ),
                state = table.Column<JsonElement>(type: "jsonb", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_stock_position_current", x => new
                {
                    x.organization_key,
                    x.stream_id,
                });
                table.CheckConstraint("ck_stock_position_current_version", "version > 0");
                table.ForeignKey(
                    name: "FK_stock_position_current_event_streams_organization_key_strea~",
                    columns: x => new { x.organization_key, x.stream_id },
                    principalSchema: "inventory",
                    principalTable: "event_streams",
                    principalColumns: ["organization_key", "id"],
                    onDelete: ReferentialAction.Restrict
                );
            }
        );

        migrationBuilder.CreateIndex(
            name: "ix_audit_subject_timeline",
            schema: "inventory",
            table: "audit_entries",
            columns: ["tenant_key", "subject_type", "subject_key", "occurred_at", "id"]
        );

        migrationBuilder.CreateIndex(
            name: "IX_events_organization_key_stream_id_stream_version",
            schema: "inventory",
            table: "events",
            columns: ["organization_key", "stream_id", "stream_version"],
            unique: true
        );

        migrationBuilder.CreateIndex(
            name: "IX_stock_availability_organization_key_sku",
            schema: "inventory",
            table: "stock_availability",
            columns: ["organization_key", "sku"],
            unique: true
        );
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""DROP TABLE "inventory"."outbox_messages";""");
        migrationBuilder.Sql("""DROP TABLE "inventory"."inbox_messages";""");

        migrationBuilder.DropTable(name: "audit_entries", schema: "inventory");

        migrationBuilder.DropTable(name: "events", schema: "inventory");

        migrationBuilder.DropTable(name: "stock_availability", schema: "inventory");

        migrationBuilder.DropTable(name: "stock_position_current", schema: "inventory");

        migrationBuilder.DropTable(name: "stock_reservations", schema: "inventory");

        migrationBuilder.DropTable(name: "event_streams", schema: "inventory");
    }
}
