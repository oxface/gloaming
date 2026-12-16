using Gloaming.Messaging.TestSupport;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Gloaming.Messaging.Delivery.IntegrationTests;

// Read-only views of the sample's provided outbox and inbox tables, so proofs can assert stored
// state with LINQ. The sample contexts don't map these tables; storage writes them through
// ADO.NET. Each database holds only its own module's table, so query only that view.
internal sealed class DeliveryRows(DbContextOptions<DeliveryRows> options) : DbContext(options)
{
    internal static DeliveryRows Create(string connection) =>
        new(new DbContextOptionsBuilder<DeliveryRows>().UseNpgsql(connection).Options);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.MapOutboxRows(ExportDbContext.Outbox.Schema, ExportDbContext.Outbox.Name);
        modelBuilder.MapInboxRows(RenderDbContext.Inbox.Schema, RenderDbContext.Inbox.Name);
    }

    // How many tables in the database have the provided outbox shape: only an outbox row
    // carries a dispatch lease. A module without an outbox has none.
    internal static Task<long> OutboxTableCountAsync(
        string connection,
        CancellationToken cancellationToken
    ) => TablesWithColumnAsync(connection, "lease_token", cancellationToken);

    // How many tables in the database have the provided inbox shape: only an inbox row carries
    // a receipt. A module without an inbox has none.
    internal static Task<long> InboxTableCountAsync(
        string connection,
        CancellationToken cancellationToken
    ) => TablesWithColumnAsync(connection, "receipt_id", cancellationToken);

    private static async Task<long> TablesWithColumnAsync(
        string connection,
        string column,
        CancellationToken cancellationToken
    )
    {
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT count(DISTINCT (table_schema, table_name)) FROM information_schema.columns
            WHERE column_name = @column
                AND table_schema NOT IN ('pg_catalog', 'information_schema')
            """,
            database
        );
        command.Parameters.AddWithValue("column", column);
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }
}
