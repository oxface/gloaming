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

        // Gloaming.Messaging.Postgres: PostgresMessagingSchema.CreateOutboxTableSql(ExportDbContext.Outbox).
        migrationBuilder.Sql(
            """
            CREATE TABLE "exports"."outgoing_work" (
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
            CREATE INDEX ON "exports"."outgoing_work" (available_at, lease_until, message_id) WHERE dispatched_at IS NULL AND dead_lettered_at IS NULL;
            CREATE INDEX ON "exports"."outgoing_work" (destination, dead_lettered_at, message_id) WHERE dispatched_at IS NULL AND dead_lettered_at IS NOT NULL;
            CREATE INDEX ON "exports"."outgoing_work" (destination, dispatched_at, message_id) WHERE dispatched_at IS NOT NULL;
            """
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
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""DROP TABLE "exports"."outgoing_work";""");

        migrationBuilder.DropTable(name: "requests", schema: "exports");
    }
}
