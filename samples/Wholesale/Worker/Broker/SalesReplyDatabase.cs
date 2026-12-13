using Gloaming.Samples.Wholesale.Sales;
using Npgsql;

namespace Gloaming.Samples.Wholesale.Worker.Broker;

// Finite sample provisioning against existing module storage. No worker-startup DDL.
internal static class SalesReplyDatabase
{
    private static readonly string[] ProtectedTables = ["workflow_instances", "inbox_messages"];
    private static readonly string[] InboxUpdates =
    [
        "processed_at",
        "available_at",
        "revision",
        "failure_count",
        "failures_since_redrive",
        "last_failed_at",
        "last_failure_code",
        "dead_lettered_at",
    ];

    // EF returns generated insertion defaults, and the outbox guard reads them back by message_id
    // when the processor saves again. This grants no envelope SELECT or lifecycle UPDATE.
    private static readonly string[] OutboxReads =
    [
        "message_id",
        "queued_at",
        "available_at",
        "revision",
        "failure_count",
        "failures_since_redrive",
        "redrive_count",
    ];

    internal static async Task ProvisionAsync(
        string setupConnection,
        string runtimeConnection,
        CancellationToken cancellationToken
    )
    {
        var runtime = new NpgsqlConnectionStringBuilder(runtimeConnection);
        ArgumentException.ThrowIfNullOrWhiteSpace(runtime.Username);
        ArgumentException.ThrowIfNullOrEmpty(runtime.Password);

        await using (var connection = new NpgsqlConnection(setupConnection))
        {
            await connection.OpenAsync(cancellationToken);
            await using var check = new NpgsqlCommand(
                """
                SELECT current_user <> @runtime AND NOT EXISTS (
                    SELECT 1 FROM unnest(@tables) required(name)
                    WHERE NOT EXISTS (SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                        WHERE n.nspname = 'sales' AND c.relname = required.name
                            AND c.relkind = 'r' AND c.relowner = current_user::regrole))
                """,
                connection
            );
            check.Parameters.AddWithValue("runtime", runtime.Username);
            check.Parameters.AddWithValue(
                "tables",
                ProtectedTables.Append("outbox_messages").ToArray()
            );
            if (await check.ExecuteScalarAsync(cancellationToken) is not true)
                throw new InvalidOperationException(
                    "Provision Sales replies using the existing table owner after explicit module setup."
                );
        }

        await SalesRowSecurityPolicies.MigrateReplyAsync(setupConnection, cancellationToken);

        await using (var connection = new NpgsqlConnection(setupConnection))
        {
            await connection.OpenAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await using (
                var format = new NpgsqlCommand(
                    "SELECT format('CREATE ROLE %I LOGIN PASSWORD %L NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE NOREPLICATION NOINHERIT', @role, @password)",
                    connection,
                    transaction
                )
            )
            {
                format.Parameters.AddWithValue("role", runtime.Username);
                format.Parameters.AddWithValue("password", runtime.Password);
                string sql = (string)(await format.ExecuteScalarAsync(cancellationToken))!;
                await using var create = new NpgsqlCommand(sql, connection, transaction);
                await create.ExecuteNonQueryAsync(cancellationToken);
            }

            using var identifiers = new NpgsqlCommandBuilder();
            string role = identifiers.QuoteIdentifier(runtime.Username);
            string updates = string.Join(", ", InboxUpdates.Select(identifiers.QuoteIdentifier));
            string reads = string.Join(", ", OutboxReads.Select(identifiers.QuoteIdentifier));
            await using (
                var grant = new NpgsqlCommand(
                    $"""
                    GRANT USAGE ON SCHEMA sales TO {role};
                    GRANT SELECT, UPDATE ON sales.workflow_instances TO {role};
                    GRANT SELECT ON sales.inbox_messages TO {role};
                    GRANT UPDATE ({updates}) ON sales.inbox_messages TO {role};
                    GRANT INSERT ON sales.outbox_messages TO {role};
                    GRANT SELECT ({reads}) ON sales.outbox_messages TO {role};
                    """,
                    connection,
                    transaction
                )
            )
                await grant.ExecuteNonQueryAsync(cancellationToken);

            await transaction.CommitAsync(cancellationToken);
        }

        await VerifyAsync(runtimeConnection, cancellationToken);
    }

    internal static async Task VerifyAsync(
        string runtimeConnection,
        CancellationToken cancellationToken
    )
    {
        // The library verifier certifies the workflow and inbox policies, the login's role
        // attributes and ownership, their schema's CREATE and the empty tenant baseline.
        await SalesRowSecurityPolicies.VerifyReplyAsync(runtimeConnection, cancellationToken);

        // The grant inventory and the command-specific outbox policies are this host's own.
        var runtime = new NpgsqlConnectionStringBuilder(runtimeConnection);
        await using var connection = new NpgsqlConnection(runtimeConnection);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT current_user = @runtime AND r.rolcanlogin AND NOT r.rolcreatedb
                AND NOT EXISTS (SELECT 1 FROM pg_auth_members WHERE member = r.oid)
                AND NOT has_database_privilege(r.oid, current_database(), 'CREATE')
                AND NOT EXISTS (SELECT 1 FROM pg_namespace n
                    WHERE n.nspname !~ '^pg_' AND n.nspname <> 'information_schema'
                        AND (has_schema_privilege(r.oid, n.oid, 'CREATE')
                            OR pg_has_role(r.oid, n.nspowner, 'MEMBER')))
                AND NOT EXISTS (
                    SELECT 1 FROM unnest(@protected) required(name)
                    WHERE NOT EXISTS (
                        SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                        WHERE n.nspname = 'sales' AND c.relname = required.name AND c.relkind = 'r'
                            AND has_schema_privilege(r.oid, n.oid, 'USAGE')
                            AND has_table_privilege(r.oid, c.oid, 'SELECT')
                            AND NOT has_table_privilege(r.oid, c.oid, 'INSERT,DELETE,TRUNCATE,REFERENCES,TRIGGER,MAINTAIN')
                            AND NOT has_any_column_privilege(r.oid, c.oid, 'INSERT,REFERENCES,SELECT WITH GRANT OPTION,UPDATE WITH GRANT OPTION')
                            AND ((c.relname = 'workflow_instances' AND has_table_privilege(r.oid, c.oid, 'UPDATE'))
                                OR (c.relname = 'inbox_messages' AND NOT has_table_privilege(r.oid, c.oid, 'UPDATE')
                                    AND NOT EXISTS (SELECT 1 FROM pg_attribute a
                                        WHERE a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped
                                            AND has_column_privilege(r.oid, c.oid, a.attnum, 'UPDATE') <> (a.attname = ANY(@inboxUpdates)))))
                    )
                )
                AND EXISTS (
                    SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                    WHERE n.nspname = 'sales' AND c.relname = 'outbox_messages' AND c.relkind = 'r'
                        AND NOT pg_has_role(r.oid, c.relowner, 'MEMBER')
                        AND has_table_privilege(r.oid, c.oid, 'INSERT')
                        AND NOT has_table_privilege(r.oid, c.oid, 'SELECT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER,MAINTAIN')
                        AND NOT has_any_column_privilege(r.oid, c.oid, 'UPDATE,REFERENCES,INSERT WITH GRANT OPTION,SELECT WITH GRANT OPTION')
                        AND NOT EXISTS (SELECT 1 FROM pg_attribute a
                            WHERE a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped
                                AND has_column_privilege(r.oid, c.oid, a.attnum, 'SELECT') <> (a.attname = ANY(@outboxReads)))
                )
                AND NOT EXISTS (
                    SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                    WHERE n.nspname !~ '^pg_' AND n.nspname <> 'information_schema'
                        AND NOT (n.nspname = 'sales' AND c.relname = ANY(@allTables))
                        AND ((c.relkind IN ('r', 'p', 'v', 'm', 'f')
                            AND (pg_has_role(r.oid, c.relowner, 'MEMBER')
                                OR has_table_privilege(r.oid, c.oid, 'SELECT,INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER,MAINTAIN')
                                OR has_any_column_privilege(r.oid, c.oid, 'SELECT,INSERT,UPDATE,REFERENCES')))
                            OR (c.relkind = 'S' AND (pg_has_role(r.oid, c.relowner, 'MEMBER')
                                OR has_sequence_privilege(r.oid, c.oid, 'USAGE,SELECT,UPDATE'))))
                )
            FROM pg_roles r WHERE r.rolname = current_user
            """,
            connection
        );
        command.Parameters.AddWithValue("runtime", runtime.Username ?? "");
        command.Parameters.AddWithValue("protected", ProtectedTables);
        command.Parameters.AddWithValue(
            "allTables",
            ProtectedTables.Append("outbox_messages").ToArray()
        );
        command.Parameters.AddWithValue("inboxUpdates", InboxUpdates);
        command.Parameters.AddWithValue("outboxReads", OutboxReads);
        if (
            await command.ExecuteScalarAsync(cancellationToken) is not true
            || !await SalesOutboxPolicies.VerifyAsync(
                connection,
                requireTenantWrites: true,
                cancellationToken
            )
        )
            throw new InvalidOperationException(
                "The Sales reply role, policy inventory or grants are unsafe."
            );
    }
}
