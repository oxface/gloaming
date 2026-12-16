using System.Text.Json;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Gloaming.EventSourcing.CounterStorage;

// The options select the database; the payload mapping is the consumer's JSON column for that
// database, such as jsonb on PostgreSQL or text through a value converter elsewhere.
public sealed class StorageDbContext(
    DbContextOptions<StorageDbContext> options,
    Func<PropertyBuilder<JsonElement>, PropertyBuilder<JsonElement>> mapPayload
) : DbContext(options)
{
    public DbSet<EventStreamRecord> Streams => Set<EventStreamRecord>();
    public DbSet<StoredEventRecord> Events => Set<StoredEventRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ConfigureEventSourcingStorage<EventStreamRecord, StoredEventRecord>(
            new EventSourcingStorageOptions
            {
                Schema = "journal",
                StreamsTable = "streams",
                EventsTable = "facts",
            }
        );
        modelBuilder
            .Entity<EventStreamRecord>()
            .Property(row => row.Description)
            .HasColumnName("description")
            .HasMaxLength(128);
        mapPayload(modelBuilder.Entity<StoredEventRecord>().Property(row => row.Payload));
    }
}
