using Gloaming.Samples.Wholesale.Sales.RowSecurity;
using Npgsql;

namespace Gloaming.Samples.Wholesale.Worker;

// The worker's two restricted logins: Sales for the broker and local workflow roles, and
// Inventory for those roles, the Inventory operator commands and stock regeneration. The finite
// --role setup of either transport creates both after the module migrations; each of those other
// paths verifies the logins it holds before any business work. The dedicated dispatch and reply
// roles keep their own logins.
public static class WorkerLogins
{
    // Workflow state, both messaging tables and command receipts. The workflows never delete, and
    // receipts are append-only.
    internal static readonly TableGrant[] Sales =
    [
        .. Writable("sales.workflow_instances"),
        .. Writable("sales.inbox_messages"),
        .. Writable("sales.outbox_messages"),
        new("sales.command_receipts", "SELECT"),
        new("sales.command_receipts", "INSERT"),
    ];

    // Stock position events and their inline views, reservations and both messaging tables. Events
    // are append-only.
    internal static readonly TableGrant[] Inventory =
    [
        .. Writable("inventory.event_streams"),
        new("inventory.events", "SELECT"),
        new("inventory.events", "INSERT"),
        .. Writable("inventory.stock_position_current"),
        .. Writable("inventory.stock_availability"),
        .. Writable("inventory.stock_reservations"),
        .. Writable("inventory.inbox_messages"),
        .. Writable("inventory.outbox_messages"),
    ];

    /// <summary>Creates the Sales login with the table owner's connection, after the Sales
    /// migrations, then verifies it.</summary>
    public static Task CreateSalesAsync(
        string setupConnection,
        string salesConnection,
        CancellationToken cancellationToken
    ) => CreateAsync(setupConnection, salesConnection, Sales, cancellationToken);

    /// <summary>Creates the Inventory login with the table owner's connection, after the Inventory
    /// migrations, then verifies it.</summary>
    public static Task CreateInventoryAsync(
        string setupConnection,
        string inventoryConnection,
        CancellationToken cancellationToken
    ) => CreateAsync(setupConnection, inventoryConnection, Inventory, cancellationToken);

    /// <summary>Refuses a Sales connection whose login holds more or less than its declared
    /// grants, including a superuser.</summary>
    public static Task VerifySalesAsync(
        string salesConnection,
        CancellationToken cancellationToken
    ) => RuntimeLogin.VerifyAsync(salesConnection, Sales, cancellationToken);

    /// <summary>Refuses an Inventory connection whose login holds more or less than its declared
    /// grants, including a superuser.</summary>
    public static Task VerifyInventoryAsync(
        string inventoryConnection,
        CancellationToken cancellationToken
    ) => RuntimeLogin.VerifyAsync(inventoryConnection, Inventory, cancellationToken);

    private static async Task CreateAsync(
        string setupConnection,
        string runtimeConnection,
        TableGrant[] grants,
        CancellationToken cancellationToken
    )
    {
        await using (var setup = new NpgsqlConnection(setupConnection))
        {
            await setup.OpenAsync(cancellationToken);
            await using var transaction = await setup.BeginTransactionAsync(cancellationToken);
            await RuntimeLogin.CreateAsync(
                setup,
                transaction,
                runtimeConnection,
                grants,
                cancellationToken
            );
            await transaction.CommitAsync(cancellationToken);
        }

        await RuntimeLogin.VerifyAsync(runtimeConnection, grants, cancellationToken);
    }

    private static TableGrant[] Writable(string table) =>
        [new(table, "SELECT"), new(table, "INSERT"), new(table, "UPDATE")];
}
