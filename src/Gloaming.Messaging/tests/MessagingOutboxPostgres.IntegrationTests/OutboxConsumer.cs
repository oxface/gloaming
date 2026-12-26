using Gloaming.Messaging.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.OutboxPostgres.IntegrationTests;

public sealed class OutboxConsumer(DbContextOptions<OutboxConsumer> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // A read-only view of the outbox table, which the storage DDL creates.
        modelBuilder.MapOutboxRows(OutboxProof.Table.Schema, OutboxProof.Table.Name);
        var state = modelBuilder.Entity<BusinessState>();
        state.ToTable("business", "messages");
        state.HasKey(row => row.Id);
        state.Property(row => row.Version).IsConcurrencyToken();
    }
}
