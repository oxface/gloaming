using Gloaming.Messaging.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.InboxPostgres.IntegrationTests;

public sealed class InboxConsumer(DbContextOptions<InboxConsumer> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.MapInboxRows(InboxProof.Inbox.Schema, InboxProof.Inbox.Name);
        modelBuilder.MapOutboxRows(InboxProof.Outbox.Schema, InboxProof.Outbox.Name);
        modelBuilder.Entity<HandledItem>().ToTable("handled", "receiver").HasKey(row => row.Id);
        modelBuilder.Entity<SharedState>().ToTable("state", "receiver").HasKey(row => row.Id);
        modelBuilder.Entity<SharedState>().Property(row => row.Version).IsConcurrencyToken();
    }
}
