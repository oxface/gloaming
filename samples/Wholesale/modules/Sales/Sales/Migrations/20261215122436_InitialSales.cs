using System;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Gloaming.Samples.Wholesale.Sales.Migrations;

/// <inheritdoc />
public partial class InitialSales : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(name: "sales");

        migrationBuilder.CreateTable(
            name: "audit_entries",
            schema: "sales",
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
            name: "command_receipts",
            schema: "sales",
            columns: table => new
            {
                organization_key = table.Column<string>(
                    type: "character varying(256)",
                    maxLength: 256,
                    nullable: false,
                    collation: "C"
                ),
                operation = table.Column<string>(
                    type: "character varying(128)",
                    maxLength: 128,
                    nullable: false,
                    collation: "C"
                ),
                operation_id = table.Column<Guid>(type: "uuid", nullable: false),
                format_version = table.Column<int>(type: "integer", nullable: false),
                input = table.Column<string>(type: "text", nullable: false),
                result = table.Column<string>(type: "text", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_command_receipts", x => new
                {
                    x.organization_key,
                    x.operation,
                    x.operation_id,
                });
                table.CheckConstraint("ck_command_receipt_format", "format_version > 0");
            }
        );

        migrationBuilder.CreateTable(
            name: "customer_profiles",
            schema: "sales",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                organization_key = table.Column<string>(
                    type: "character varying(256)",
                    maxLength: 256,
                    nullable: false
                ),
                code = table.Column<string>(
                    type: "character varying(128)",
                    maxLength: 128,
                    nullable: false
                ),
                display_name = table.Column<string>(
                    type: "character varying(256)",
                    maxLength: 256,
                    nullable: false
                ),
                version = table.Column<long>(type: "bigint", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_customer_profiles", x => x.id);
                table.UniqueConstraint("AK_customer_profiles_organization_key_id", x => new
                {
                    x.organization_key,
                    x.id,
                });
                table.CheckConstraint("positive_version", "version >= 1");
            }
        );

        migrationBuilder.CreateTable(
            name: "inbox_messages",
            schema: "sales",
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
                tenant_key = table.Column<string>(type: "text", nullable: false),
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
                table.PrimaryKey("PK_inbox_messages", x => new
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
            name: "outbox_messages",
            schema: "sales",
            columns: table => new
            {
                message_id = table.Column<Guid>(type: "uuid", nullable: false),
                destination = table.Column<string>(type: "text", nullable: false),
                message_name = table.Column<string>(type: "text", nullable: false),
                schema_version = table.Column<int>(type: "integer", nullable: false),
                payload = table.Column<JsonElement>(type: "jsonb", nullable: false),
                tenant_key = table.Column<string>(type: "text", nullable: false),
                correlation_id = table.Column<string>(type: "text", nullable: true),
                causation_id = table.Column<string>(type: "text", nullable: true),
                trace_parent = table.Column<string>(type: "text", nullable: true),
                trace_state = table.Column<string>(type: "text", nullable: true),
                queued_at = table.Column<DateTimeOffset>(
                    type: "timestamp with time zone",
                    nullable: false,
                    defaultValueSql: "clock_timestamp()"
                ),
                available_at = table.Column<DateTimeOffset>(
                    type: "timestamp with time zone",
                    nullable: false,
                    defaultValueSql: "clock_timestamp()"
                ),
                dispatched_at = table.Column<DateTimeOffset>(
                    type: "timestamp with time zone",
                    nullable: true
                ),
                lease_token = table.Column<Guid>(type: "uuid", nullable: true),
                lease_until = table.Column<DateTimeOffset>(
                    type: "timestamp with time zone",
                    nullable: true
                ),
                attempts = table.Column<long>(type: "bigint", nullable: false),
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
                table.PrimaryKey("PK_outbox_messages", x => x.message_id);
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
            name: "stock_issue_requests",
            schema: "sales",
            columns: table => new
            {
                OrganizationKey = table.Column<string>(
                    type: "character varying(256)",
                    maxLength: 256,
                    nullable: false
                ),
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                CommandMessageId = table.Column<Guid>(type: "uuid", nullable: false),
                StockPositionId = table.Column<Guid>(type: "uuid", nullable: false),
                ExpectedStockVersion = table.Column<long>(type: "bigint", nullable: false),
                Quantity = table.Column<decimal>(type: "numeric", nullable: false),
                ReplyDeadline = table.Column<DateTimeOffset>(
                    type: "timestamp with time zone",
                    nullable: false
                ),
                Status = table.Column<int>(type: "integer", nullable: false),
                Version = table.Column<long>(type: "bigint", nullable: false),
                RecordedStockVersion = table.Column<long>(type: "bigint", nullable: true),
                RemainingQuantity = table.Column<decimal>(type: "numeric", nullable: true),
                RecordedAt = table.Column<DateTimeOffset>(
                    type: "timestamp with time zone",
                    nullable: true
                ),
                Refusal = table.Column<int>(type: "integer", nullable: true),
                AvailableQuantity = table.Column<decimal>(type: "numeric", nullable: true),
                RequestedQuantity = table.Column<decimal>(type: "numeric", nullable: true),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_stock_issue_requests", x => new { x.OrganizationKey, x.Id });
                table.CheckConstraint(
                    "valid_request",
                    "\"Quantity\" > 0 AND \"ExpectedStockVersion\" >= 1 AND \"Version\" >= 1 AND \"Status\" BETWEEN 1 AND 4"
                );
            }
        );

        migrationBuilder.CreateTable(
            name: "workflow_instances",
            schema: "sales",
            columns: table => new
            {
                WorkflowType = table.Column<string>(
                    type: "character varying(256)",
                    maxLength: 256,
                    nullable: false
                ),
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                TenantKey = table.Column<string>(
                    type: "character varying(256)",
                    maxLength: 256,
                    nullable: true
                ),
                DefinitionVersion = table.Column<int>(type: "integer", nullable: false),
                Version = table.Column<long>(type: "bigint", nullable: false),
                Status = table.Column<int>(type: "integer", nullable: false),
                ContinuationName = table.Column<string>(
                    type: "character varying(256)",
                    maxLength: 256,
                    nullable: true
                ),
                PendingCommandId = table.Column<Guid>(type: "uuid", nullable: true),
                InitialInput = table.Column<JsonElement>(type: "jsonb", nullable: false),
                State = table.Column<JsonElement>(type: "jsonb", nullable: false),
                Operations = table.Column<string>(type: "jsonb", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_workflow_instances", x => new { x.WorkflowType, x.Id });
            }
        );

        migrationBuilder.CreateTable(
            name: "customer_addresses",
            schema: "sales",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                customer_id = table.Column<Guid>(type: "uuid", nullable: false),
                organization_key = table.Column<string>(
                    type: "character varying(256)",
                    maxLength: 256,
                    nullable: false
                ),
                address_line = table.Column<string>(
                    type: "character varying(512)",
                    maxLength: 512,
                    nullable: false
                ),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_customer_addresses", x => x.id);
                table.ForeignKey(
                    name: "FK_customer_addresses_customer_profiles_organization_key_custo~",
                    columns: x => new { x.organization_key, x.customer_id },
                    principalSchema: "sales",
                    principalTable: "customer_profiles",
                    principalColumns: ["organization_key", "id"],
                    onDelete: ReferentialAction.Restrict
                );
            }
        );

        migrationBuilder.CreateTable(
            name: "customer_order_allowances",
            schema: "sales",
            columns: table => new
            {
                organization_key = table.Column<string>(
                    type: "character varying(256)",
                    maxLength: 256,
                    nullable: false
                ),
                customer_id = table.Column<Guid>(type: "uuid", nullable: false),
                currency = table.Column<string>(
                    type: "character varying(3)",
                    maxLength: 3,
                    nullable: false
                ),
                ceiling = table.Column<decimal>(type: "numeric", nullable: false),
                reserved = table.Column<decimal>(type: "numeric", nullable: false),
                version = table.Column<long>(type: "bigint", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_customer_order_allowances", x => new
                {
                    x.organization_key,
                    x.customer_id,
                    x.currency,
                });
                table.CheckConstraint(
                    "ck_order_allowance_amounts",
                    "ceiling > 0 AND reserved >= 0 AND reserved <= ceiling"
                );
                table.CheckConstraint("ck_order_allowance_version", "version > 0");
                table.ForeignKey(
                    name: "FK_customer_order_allowances_customer_profiles_organization_ke~",
                    columns: x => new { x.organization_key, x.customer_id },
                    principalSchema: "sales",
                    principalTable: "customer_profiles",
                    principalColumns: ["organization_key", "id"],
                    onDelete: ReferentialAction.Restrict
                );
            }
        );

        migrationBuilder.CreateTable(
            name: "draft_orders",
            schema: "sales",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                organization_key = table.Column<string>(
                    type: "character varying(256)",
                    maxLength: 256,
                    nullable: false
                ),
                customer_id = table.Column<Guid>(type: "uuid", nullable: false),
                code = table.Column<string>(
                    type: "character varying(128)",
                    maxLength: 128,
                    nullable: false
                ),
                version = table.Column<long>(type: "bigint", nullable: false),
                is_submitted = table.Column<bool>(type: "boolean", nullable: false),
                currency = table.Column<string>(
                    type: "character varying(3)",
                    maxLength: 3,
                    nullable: false
                ),
                total_limit = table.Column<decimal>(type: "numeric", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_draft_orders", x => new { x.organization_key, x.id });
                table.CheckConstraint("ck_draft_order_limit", "total_limit > 0");
                table.CheckConstraint("ck_draft_order_version", "version > 0");
                table.ForeignKey(
                    name: "fk_draft_orders_customer",
                    columns: x => new { x.organization_key, x.customer_id },
                    principalSchema: "sales",
                    principalTable: "customer_profiles",
                    principalColumns: ["organization_key", "id"],
                    onDelete: ReferentialAction.Restrict
                );
            }
        );

        migrationBuilder.CreateTable(
            name: "draft_order_grants",
            schema: "sales",
            columns: table => new
            {
                organization_key = table.Column<string>(
                    type: "character varying(256)",
                    maxLength: 256,
                    nullable: false
                ),
                order_id = table.Column<Guid>(type: "uuid", nullable: false),
                subject_kind = table.Column<int>(type: "integer", nullable: false),
                subject_key = table.Column<string>(
                    type: "character varying(256)",
                    maxLength: 256,
                    nullable: false
                ),
                permission = table.Column<int>(type: "integer", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_draft_order_grants", x => new
                {
                    x.organization_key,
                    x.order_id,
                    x.subject_kind,
                    x.subject_key,
                    x.permission,
                });
                table.CheckConstraint("ck_draft_grant_key", "subject_key ~ '[^[:space:]]'");
                table.CheckConstraint("ck_draft_grant_permission", "permission IN (1, 2)");
                table.CheckConstraint("ck_draft_grant_subject", "subject_kind IN (2, 3)");
                table.ForeignKey(
                    name: "FK_draft_order_grants_draft_orders_organization_key_order_id",
                    columns: x => new { x.organization_key, x.order_id },
                    principalSchema: "sales",
                    principalTable: "draft_orders",
                    principalColumns: ["organization_key", "id"],
                    onDelete: ReferentialAction.Restrict
                );
            }
        );

        migrationBuilder.CreateTable(
            name: "draft_order_lines",
            schema: "sales",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                order_id = table.Column<Guid>(type: "uuid", nullable: false),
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
                quantity = table.Column<decimal>(type: "numeric", nullable: false),
                unit_price = table.Column<decimal>(type: "numeric", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_draft_order_lines", x => new
                {
                    x.organization_key,
                    x.order_id,
                    x.id,
                });
                table.CheckConstraint("ck_draft_line_price", "unit_price >= 0");
                table.CheckConstraint("ck_draft_line_quantity", "quantity > 0");
                table.ForeignKey(
                    name: "fk_draft_order_lines_order",
                    columns: x => new { x.organization_key, x.order_id },
                    principalSchema: "sales",
                    principalTable: "draft_orders",
                    principalColumns: ["organization_key", "id"],
                    onDelete: ReferentialAction.Restrict
                );
            }
        );

        migrationBuilder.CreateIndex(
            name: "ix_audit_subject_timeline",
            schema: "sales",
            table: "audit_entries",
            columns: ["tenant_key", "subject_type", "subject_key", "occurred_at", "id"]
        );

        migrationBuilder.CreateIndex(
            name: "IX_customer_addresses_organization_key_customer_id",
            schema: "sales",
            table: "customer_addresses",
            columns: ["organization_key", "customer_id"],
            unique: true
        );

        migrationBuilder.CreateIndex(
            name: "IX_customer_profiles_organization_key_code",
            schema: "sales",
            table: "customer_profiles",
            columns: ["organization_key", "code"],
            unique: true
        );

        migrationBuilder.CreateIndex(
            name: "IX_draft_order_grants_organization_key_subject_kind_subject_ke~",
            schema: "sales",
            table: "draft_order_grants",
            columns: ["organization_key", "subject_kind", "subject_key", "order_id"]
        );

        migrationBuilder.CreateIndex(
            name: "IX_draft_orders_organization_key_customer_id",
            schema: "sales",
            table: "draft_orders",
            columns: ["organization_key", "customer_id"]
        );

        migrationBuilder.CreateIndex(
            name: "ux_draft_orders_code",
            schema: "sales",
            table: "draft_orders",
            columns: ["organization_key", "code"],
            unique: true
        );

        migrationBuilder.CreateIndex(
            name: "IX_inbox_messages_subscription_key_available_at_received_at",
            schema: "sales",
            table: "inbox_messages",
            columns: ["subscription_key", "available_at", "received_at"],
            filter: "processed_at IS NULL AND dead_lettered_at IS NULL"
        );

        migrationBuilder.CreateIndex(
            name: "IX_inbox_messages_subscription_key_producer_key_dead_lettered_~",
            schema: "sales",
            table: "inbox_messages",
            columns: ["subscription_key", "producer_key", "dead_lettered_at", "message_id"],
            filter: "processed_at IS NULL AND dead_lettered_at IS NOT NULL"
        );

        migrationBuilder.CreateIndex(
            name: "IX_inbox_messages_subscription_key_producer_key_processed_at_m~",
            schema: "sales",
            table: "inbox_messages",
            columns: ["subscription_key", "producer_key", "processed_at", "message_id"],
            filter: "processed_at IS NOT NULL AND dead_lettered_at IS NULL"
        );

        migrationBuilder.CreateIndex(
            name: "IX_outbox_messages_available_at_lease_until_message_id",
            schema: "sales",
            table: "outbox_messages",
            columns: ["available_at", "lease_until", "message_id"],
            filter: "dispatched_at IS NULL AND dead_lettered_at IS NULL"
        );

        migrationBuilder.CreateIndex(
            name: "IX_outbox_messages_destination_dead_lettered_at_message_id",
            schema: "sales",
            table: "outbox_messages",
            columns: ["destination", "dead_lettered_at", "message_id"],
            filter: "dispatched_at IS NULL AND dead_lettered_at IS NOT NULL"
        );

        migrationBuilder.CreateIndex(
            name: "IX_outbox_messages_destination_dispatched_at_message_id",
            schema: "sales",
            table: "outbox_messages",
            columns: ["destination", "dispatched_at", "message_id"],
            filter: "dispatched_at IS NOT NULL"
        );

        migrationBuilder.CreateIndex(
            name: "IX_stock_issue_requests_CommandMessageId",
            schema: "sales",
            table: "stock_issue_requests",
            column: "CommandMessageId",
            unique: true
        );

        migrationBuilder.CreateIndex(
            name: "IX_stock_issue_requests_OrganizationKey_Status_ReplyDeadline",
            schema: "sales",
            table: "stock_issue_requests",
            columns: ["OrganizationKey", "Status", "ReplyDeadline"]
        );
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "audit_entries", schema: "sales");

        migrationBuilder.DropTable(name: "command_receipts", schema: "sales");

        migrationBuilder.DropTable(name: "customer_addresses", schema: "sales");

        migrationBuilder.DropTable(name: "customer_order_allowances", schema: "sales");

        migrationBuilder.DropTable(name: "draft_order_grants", schema: "sales");

        migrationBuilder.DropTable(name: "draft_order_lines", schema: "sales");

        migrationBuilder.DropTable(name: "inbox_messages", schema: "sales");

        migrationBuilder.DropTable(name: "outbox_messages", schema: "sales");

        migrationBuilder.DropTable(name: "stock_issue_requests", schema: "sales");

        migrationBuilder.DropTable(name: "workflow_instances", schema: "sales");

        migrationBuilder.DropTable(name: "draft_orders", schema: "sales");

        migrationBuilder.DropTable(name: "customer_profiles", schema: "sales");
    }
}
