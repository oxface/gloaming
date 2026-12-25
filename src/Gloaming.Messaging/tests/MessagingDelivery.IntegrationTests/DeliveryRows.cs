using Gloaming.Messaging.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.Delivery.IntegrationTests;

// Read-only views of the sample's provided outbox and inbox tables, so proofs can assert stored
// state with LINQ. The sample contexts have no row class for these tables; storage writes them
// through ADO.NET. Each database holds only its own module's table, so query only that view.
internal sealed class DeliveryRows(DbContextOptions<DeliveryRows> options) : DbContext(options)
{
    internal static DeliveryRows Create(string connection) =>
        new(new DbContextOptionsBuilder<DeliveryRows>().UseNpgsql(connection).Options);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.MapOutboxRows(ExportDbContext.Outbox.Schema, ExportDbContext.Outbox.Name);
        modelBuilder.MapInboxRows(RenderDbContext.Inbox.Schema, RenderDbContext.Inbox.Name);
    }
}
