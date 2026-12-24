using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Sales.RowSecurity;
using Npgsql;

namespace Gloaming.Samples.Wholesale.Api;

// The HTTP host's three restricted logins, one per module: Access, Sales, which works under the
// Sales HTTP row security policies, and Inventory, which only reads the stock catalog. Finite setup
// creates them; every HTTP startup verifies them before it accepts a request.
public static class ApiLogins
{
    // Admission and membership administration with its audit.
    internal static readonly TableGrant[] Access =
    [
        new("access.external_identities", "SELECT"),
        new("access.organizations", "SELECT"),
        // SELECT FOR UPDATE requires UPDATE on at least one Organization column.
        new("access.organizations", "UPDATE", "id"),
        new("access.memberships", "SELECT"),
        new("access.memberships", "UPDATE", "status", "revision"),
        new("access.audit_entries", "SELECT"),
        new("access.audit_entries", "INSERT"),
    ];

    // Profiles and drafts under the tenant policies. Draft grants, audit entries and command
    // receipts are append-only for this host, and it only reserves existing order allowances.
    internal static readonly TableGrant[] Sales =
    [
        .. Writable("sales.customer_profiles"),
        .. Writable("sales.customer_addresses"),
        .. Writable("sales.draft_orders"),
        .. Writable("sales.draft_order_lines"),
        new("sales.draft_order_grants", "SELECT"),
        new("sales.draft_order_grants", "INSERT"),
        new("sales.customer_order_allowances", "SELECT"),
        new("sales.customer_order_allowances", "UPDATE"),
        new("sales.audit_entries", "SELECT"),
        new("sales.audit_entries", "INSERT"),
        new("sales.command_receipts", "SELECT"),
        new("sales.command_receipts", "INSERT"),
    ];

    // The stock catalog.
    internal static readonly TableGrant[] Inventory =
    [
        new("inventory.stock_availability", "SELECT"),
    ];

    /// <summary>Applies the Sales HTTP policies and creates each missing login with its grants.
    /// Run it with the table owner's connection, after the module migrations. An existing login is
    /// not altered; the final verification rejects one that differs.</summary>
    public static async Task CreateAsync(
        string ownerConnection,
        string accessConnection,
        string salesConnection,
        string inventoryConnection,
        CancellationToken cancellationToken
    )
    {
        await SalesRowSecurityPolicies.ApplyHttpAsync(ownerConnection, cancellationToken);
        await using (var owner = new NpgsqlConnection(ownerConnection))
        {
            await owner.OpenAsync(cancellationToken);
            await using var transaction = await owner.BeginTransactionAsync(cancellationToken);
            foreach (
                var (connection, grants) in new[]
                {
                    (accessConnection, Access),
                    (salesConnection, Sales),
                    (inventoryConnection, Inventory),
                }
            )
            {
                if (!await ExistsAsync(owner, transaction, connection, cancellationToken))
                    await RuntimeLogin.CreateAsync(
                        owner,
                        transaction,
                        connection,
                        grants,
                        cancellationToken
                    );
            }

            await transaction.CommitAsync(cancellationToken);
        }

        await VerifyAsync(accessConnection, salesConnection, cancellationToken);
        await VerifyInventoryAsync(inventoryConnection, cancellationToken);
    }

    /// <summary>Certifies the Sales HTTP policies and the Access and Sales logins: neither may
    /// hold more or less than its declared grants.</summary>
    public static async Task VerifyAsync(
        string accessConnection,
        string salesConnection,
        CancellationToken cancellationToken
    )
    {
        await SalesRowSecurityPolicies.VerifyHttpAsync(salesConnection, cancellationToken);
        await RuntimeLogin.VerifyAsync(salesConnection, Sales, cancellationToken);
        await RuntimeLogin.VerifyAsync(accessConnection, Access, cancellationToken);
    }

    /// <summary>Refuses an Inventory connection whose login holds more or less than its declared
    /// grants, including a superuser.</summary>
    public static Task VerifyInventoryAsync(
        string inventoryConnection,
        CancellationToken cancellationToken
    ) => RuntimeLogin.VerifyAsync(inventoryConnection, Inventory, cancellationToken);

    private static async Task<bool> ExistsAsync(
        NpgsqlConnection owner,
        NpgsqlTransaction transaction,
        string runtimeConnection,
        CancellationToken cancellationToken
    )
    {
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = @role)",
            owner,
            transaction
        );
        command.Parameters.AddWithValue(
            "role",
            new NpgsqlConnectionStringBuilder(runtimeConnection).Username!
        );
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static TableGrant[] Writable(string table) =>
        [new(table, "SELECT"), new(table, "INSERT"), new(table, "UPDATE"), new(table, "DELETE")];
}
