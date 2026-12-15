using Gloaming.Samples.Wholesale.Sales.RowSecurity;
using Npgsql;

namespace Gloaming.Samples.Wholesale.Worker.Broker;

// Consumer-owned grants for one existing table, not a general role/provisioning framework.
internal static class SalesDispatchDatabase
{
    private static readonly string[] DeliveryColumns =
    [
        "lease_token",
        "lease_until",
        "attempts",
        "available_at",
        "dispatched_at",
        "revision",
        "failure_count",
        "failures_since_redrive",
        "last_failed_at",
        "last_failure_code",
        "dead_lettered_at",
    ];

    // Delivery reads every tenant's queued envelopes and updates only their delivery state.
    private static readonly TableGrant[] Grants =
    [
        new("sales.outbox_messages", "SELECT"),
        new("sales.outbox_messages", "UPDATE", DeliveryColumns),
    ];

    internal static async Task ProvisionAsync(
        string setupConnection,
        string runtimeConnection,
        CancellationToken cancellationToken
    )
    {
        await using (var connection = new NpgsqlConnection(setupConnection))
        {
            await connection.OpenAsync(cancellationToken);
            // Without the outbox table the grant fails and the role is rolled back with it.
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
        await RuntimeLogin.VerifyAsync(runtimeConnection, Grants, cancellationToken);
        await using var connection = new NpgsqlConnection(runtimeConnection);
        await connection.OpenAsync(cancellationToken);
        if (
            !await SalesOutboxPolicies.VerifyAsync(
                connection,
                requireTenantWrites: false,
                cancellationToken
            )
        )
            throw new InvalidOperationException(SalesOutboxPolicies.Unsafe);
    }
}
