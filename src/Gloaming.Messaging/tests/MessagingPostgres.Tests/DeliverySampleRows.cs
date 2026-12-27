using Gloaming.Messaging.TestSupport;
using Gloaming.Samples.Messaging.Exports;
using Gloaming.Samples.Messaging.Rendering;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.Postgres.Tests;

// Read-only views of the delivery sample's outbox and inbox tables, for which its contexts have no
// row class. Each database holds only its own module's table, so query only that view.
internal sealed class DeliverySampleRows(DbContextOptions<DeliverySampleRows> options)
    : DbContext(options)
{
    internal static DeliverySampleRows Create(string connection) =>
        new(new DbContextOptionsBuilder<DeliverySampleRows>().UseNpgsql(connection).Options);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.MapOutboxRows(ExportDbContext.Outbox.Schema, ExportDbContext.Outbox.Name);
        modelBuilder.MapInboxRows(RenderDbContext.Inbox.Schema, RenderDbContext.Inbox.Name);
    }
}
