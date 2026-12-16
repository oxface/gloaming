using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Sales.RowSecurity;
using Npgsql;

namespace Gloaming.Samples.Wholesale.Worker.Broker;

// Finite sample provisioning against existing module storage. No worker-startup DDL.
internal static class SalesReplyDatabase
{
    // Setup requires the module migrations' tables, owned by the setup login.
    private static readonly string[] OwnedTables =
    [
        "workflow_instances",
        "inbox_messages",
        "outbox_messages",
    ];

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

    // These column reads served EF's readback of generated insertion defaults and the outbox save
    // guard's key read. ADR 0050 removed both: enqueue inserts with SQL and reads nothing back.
    // The grant is kept until PostgreSQL storage reviews it. It grants no envelope SELECT or
    // lifecycle UPDATE.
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

    // The reply processor resolves workflow progress, completes its inbox rows and enqueues the
    // next commands. The tenant policies confine every row it can reach.
    private static readonly TableGrant[] Grants =
    [
        new("sales.workflow_instances", "SELECT"),
        new("sales.workflow_instances", "UPDATE"),
        new("sales.inbox_messages", "SELECT"),
        new("sales.inbox_messages", "UPDATE", InboxUpdates),
        new("sales.outbox_messages", "INSERT"),
        new("sales.outbox_messages", "SELECT", OutboxReads),
    ];

    internal static async Task ProvisionAsync(
        string setupConnection,
        string runtimeConnection,
        CancellationToken cancellationToken
    )
    {
        // Applying the reply policies would create their history table, so refuse empty or
        // foreign-owned storage first.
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
            check.Parameters.AddWithValue(
                "runtime",
                new NpgsqlConnectionStringBuilder(runtimeConnection).Username ?? ""
            );
            check.Parameters.AddWithValue("tables", OwnedTables);
            if (await check.ExecuteScalarAsync(cancellationToken) is not true)
                throw new InvalidOperationException(
                    "Provision Sales replies using the existing table owner after explicit module setup."
                );
        }

        await SalesRowSecurityPolicies.ApplyReplyAsync(setupConnection, cancellationToken);
        await using (var connection = new NpgsqlConnection(setupConnection))
        {
            await connection.OpenAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await RuntimeLogin.CreateAsync(
                connection,
                transaction,
                runtimeConnection,
                Grants,
                cancellationToken
            );
            await transaction.CommitAsync(cancellationToken);
        }

        await VerifyAsync(runtimeConnection, cancellationToken);
    }

    internal static async Task VerifyAsync(
        string runtimeConnection,
        CancellationToken cancellationToken
    )
    {
        // The library verifier certifies the workflow and inbox policies; the login and the
        // command-specific outbox policies are this host's own.
        await SalesRowSecurityPolicies.VerifyReplyAsync(runtimeConnection, cancellationToken);
        await RuntimeLogin.VerifyAsync(runtimeConnection, Grants, cancellationToken);
        await using var connection = new NpgsqlConnection(runtimeConnection);
        await connection.OpenAsync(cancellationToken);
        if (
            !await SalesOutboxPolicies.VerifyAsync(
                connection,
                requireTenantWrites: true,
                cancellationToken
            )
        )
            throw new InvalidOperationException(SalesOutboxPolicies.Unsafe);
    }
}
