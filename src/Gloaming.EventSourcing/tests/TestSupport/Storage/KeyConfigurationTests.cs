using System.Text.Json;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Gloaming.EventSourcing.TestSupport.Storage;

public abstract class KeyConfigurationTests(TestDatabase provider)
{
    [Fact]
    public void OwnershipPrefix_WithDifferentPropertyNames_IsMappedAsTheForeignKey()
    {
        var options = provider
            .Use(new DbContextOptionsBuilder<MatchingContext>(), provider.UnreachableConnection)
            .Options;
        using var database = new MatchingContext(options, provider);
        var relationship = Assert.Single(
            database.Model.FindEntityType(typeof(OwnedEvent))!.GetForeignKeys()
        );
        Assert.Equal(
            ["Owner", "Id"],
            relationship.PrincipalKey.Properties.Select(property => property.Name)
        );
        Assert.Equal(
            ["Partition", "StreamId"],
            relationship.Properties.Select(property => property.Name)
        );
    }

    [Theory]
    [InlineData("header-order")]
    [InlineData("reference-owner")]
    [InlineData("event-owner")]
    public void OwnershipPrefix_NotMatchingTheStreamKey_IsRejectedWhenTheModelIsBuilt(string fault)
    {
        var options = provider
            .Use(new DbContextOptionsBuilder<MalformedContext>(), provider.UnreachableConnection)
            .Options;
        using var database = new MalformedContext(options, fault, provider);
        Assert.Throws<InvalidOperationException>(() => database.Model);
    }

    // SQL Server scopes constraint names to the schema, so two event-sourced pairs in one schema
    // need check constraints named after their own tables.
    [Fact]
    public async Task TwoStreamAndEventTablePairs_InOneSchema_GetDistinctCheckConstraints()
    {
        string connection = await provider.CreateDatabaseAsync(
            TestContext.Current.CancellationToken
        );
        var options = provider
            .Use(new DbContextOptionsBuilder<TwoPairsContext>(), connection)
            .Options;
        await using var database = new TwoPairsContext(options, provider);
        Assert.True(
            await database.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken)
        );
        var model = database.GetService<IDesignTimeModel>().Model;
        Assert.Equal(
            ["ck_event_streams_version", "ck_order_streams_version"],
            new[] { typeof(OwnedStream), typeof(OrderStream) }.SelectMany(type =>
                model.FindEntityType(type)!.GetCheckConstraints().Select(check => check.Name)
            )
        );
        Assert.Equal(
            [
                "ck_events_schema_version",
                "ck_events_stream_version",
                "ck_order_events_schema_version",
                "ck_order_events_stream_version",
            ],
            new[] { typeof(OwnedEvent), typeof(OrderEvent) }.SelectMany(type =>
                model
                    .FindEntityType(type)!
                    .GetCheckConstraints()
                    .Select(check => check.Name)
                    .Order(StringComparer.Ordinal)
            )
        );
    }

    private sealed class MatchingContext(
        DbContextOptions<MatchingContext> options,
        TestDatabase provider
    ) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureEventSourcingStorage<OwnedStream, OwnedEvent>(
                row => new { row.Owner, row.Id },
                row => new { row.Partition, row.EventId },
                row => new { row.Partition, row.StreamId }
            );
            provider.MapJson(modelBuilder.Entity<OwnedEvent>().Property(row => row.Payload));
        }
    }

    // Every malformed variant fails model construction, so none can enter EF's model cache.
    private sealed class MalformedContext(
        DbContextOptions<MalformedContext> options,
        string fault,
        TestDatabase provider
    ) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureEventSourcingStorage<OwnedStream, OwnedEvent>(
                fault == "header-order"
                    ? row => new { row.Id, row.Owner }
                    : row => new { row.Owner, row.Id },
                fault == "event-owner"
                    ? row => row.EventId
                    : row => new { row.Partition, row.EventId },
                fault == "reference-owner"
                    ? row => row.StreamId
                    : row => new { row.Partition, row.StreamId }
            );
            provider.MapJson(modelBuilder.Entity<OwnedEvent>().Property(row => row.Payload));
        }
    }

    private sealed class TwoPairsContext(
        DbContextOptions<TwoPairsContext> options,
        TestDatabase provider
    ) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureEventSourcingStorage<OwnedStream, OwnedEvent>(
                row => new { row.Owner, row.Id },
                row => new { row.Partition, row.EventId },
                row => new { row.Partition, row.StreamId }
            );
            modelBuilder.ConfigureEventSourcingStorage<OrderStream, OrderEvent>(
                row => row.Id,
                row => row.EventId,
                row => row.StreamId,
                new() { StreamsTable = "order_streams", EventsTable = "order_events" }
            );
            provider.MapJson(modelBuilder.Entity<OwnedEvent>().Property(row => row.Payload));
            provider.MapJson(modelBuilder.Entity<OrderEvent>().Property(row => row.Payload));
        }
    }

    private sealed class OrderStream : IEventStreamRecord
    {
        public Guid Id { get; set; }
        public string StreamType { get; set; } = null!;
        public long Version { get; set; }
        public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();

        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
    }

    private sealed class OrderEvent : IStoredEventRecord
    {
        public Guid EventId { get; set; }
        public Guid StreamId { get; set; }
        public long StreamVersion { get; set; }
        public string EventName { get; set; } = null!;
        public int SchemaVersion { get; set; }
        public DateTimeOffset RecordedAt { get; set; }
        public JsonElement Payload { get; set; }
    }

    private sealed class OwnedStream : IEventStreamRecord
    {
        public string Owner { get; set; } = null!;
        public Guid Id { get; set; }
        public string StreamType { get; set; } = null!;
        public long Version { get; set; }
        public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();

        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
    }

    private sealed class OwnedEvent : IStoredEventRecord
    {
        public string Partition { get; set; } = null!;
        public Guid EventId { get; set; }
        public Guid StreamId { get; set; }
        public long StreamVersion { get; set; }
        public string EventName { get; set; } = null!;
        public int SchemaVersion { get; set; }
        public DateTimeOffset RecordedAt { get; set; }
        public JsonElement Payload { get; set; }
    }
}
