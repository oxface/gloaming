using System.Text.Json;
using Gloaming.EventSourcing;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Gloaming.EventSourcing.EventStoreBehaviour.Storage;

// SqliteKeyConfigurationTests and OwnershipPrefixTests in EventSourcingSqlite.Tests have the
// configuration cases that need only a model.
public abstract class KeyConfigurationBehaviour(TestDatabase provider)
{
    protected TestDatabase Provider => provider;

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
            new[] { typeof(OwnedStreamRow), typeof(OrderStreamRow) }.SelectMany(type =>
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
            new[] { typeof(OwnedEventRow), typeof(OrderEventRow) }.SelectMany(type =>
                model
                    .FindEntityType(type)!
                    .GetCheckConstraints()
                    .Select(check => check.Name)
                    .Order(StringComparer.Ordinal)
            )
        );
    }

    // A consumer may bind a navigation from the event to its stream after the call, and EF then
    // has one reference. The call must not refuse the model before that.
    [Fact]
    public async Task Append_WithANavigationBoundAfterTheCall_IsSaved()
    {
        var token = TestContext.Current.CancellationToken;
        string connection = await provider.CreateDatabaseAsync(token);
        await using var database = Context(connection, model =>
        {
            model.ConfigureEventSourcingStorage<LinkedStream, LinkedEvent>();
            model
                .Entity<LinkedEvent>()
                .HasOne(row => row.Stream)
                .WithMany(row => row.Events)
                .HasForeignKey(row => row.StreamId);
        });
        Assert.True(await database.Database.EnsureCreatedAsync(token));
        var store = new LinkedStore(database);
        Guid id = Guid.NewGuid();

        await using var transaction = await database.Database.BeginTransactionAsync(token);
        Assert.Null(await store.GetForWritingAsync(id, cancellationToken: token));
        await store.AppendAsync(new LinkedFact(id), token);
        await database.SaveChangesAsync(token);
        await transaction.CommitAsync(token);

        Assert.Equal(1, await database.Set<LinkedEvent>().AsNoTracking().CountAsync(token));
    }

    protected DbContext Context(string connection, Action<ModelBuilder> configure)
    {
        var options = provider
            .Use(new DbContextOptionsBuilder<ConfiguredContext>(), connection)
            .ReplaceService<IModelCacheKeyFactory, ConfigurationCacheKey>()
            .Options;
        return new ConfiguredContext(options, configure, provider);
    }

    private sealed class ConfiguredContext(
        DbContextOptions<ConfiguredContext> options,
        Action<ModelBuilder> configure,
        TestDatabase provider
    ) : DbContext(options)
    {
        public Action<ModelBuilder> Configure => configure;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            configure(modelBuilder);
            foreach (
                var type in modelBuilder
                    .Model.GetEntityTypes()
                    .Select(type => type.ClrType)
                    .Where(typeof(IStoredEventRecord).IsAssignableFrom)
                    .ToArray()
            )
                provider.MapJson(
                    modelBuilder
                        .Entity(type)
                        .Property<JsonElement>(nameof(IStoredEventRecord.Payload))
                );
        }
    }

    // One model per configuration, although they share a context type.
    private sealed class ConfigurationCacheKey : IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime) =>
            (((ConfiguredContext)context).Configure, designTime);
    }

    private sealed class LinkedStore(DbContext database)
        : EventStore<LinkedFact, object, LinkedStream, LinkedEvent>(
            database,
            new LinkedMapping(),
            new CounterClock()
        )
    {
        protected override LinkedStream CreateStream(Guid id) => new();

        // This store only starts streams; its aggregate cannot represent an existing one.
        protected override Task<LinkedFact> LoadAggregateAsync(
            LinkedStream stream,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();
    }

    private sealed class LinkedMapping : EventRecordMapping<object, LinkedStream, LinkedEvent>
    {
        public override string StreamType => "proof.linked";

        public override LinkedEvent ToRow(object fact, LinkedStream stream) =>
            new()
            {
                EventName = "proof.linked",
                SchemaVersion = 1,
                Payload = JsonElement.Parse("{}"),
            };
    }

    private sealed class LinkedFact(Guid id) : IEventSourcedAggregate<object>
    {
        public Guid Id => id;
        public long ExpectedVersion => 0;
        public long Version => 1;
        public IReadOnlyList<object> PendingEvents { get; } = [new object()];
    }

    private sealed class LinkedStream : IEventStreamRecord
    {
        public Guid Id { get; set; }
        public string StreamType { get; set; } = null!;
        public long Version { get; set; }
        public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();

        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
        public List<LinkedEvent> Events { get; } = [];
    }

    private sealed class LinkedEvent : IStoredEventRecord
    {
        public LinkedStream? Stream { get; set; }
        public Guid EventId { get; set; }
        public Guid StreamId { get; set; }
        public long StreamVersion { get; set; }
        public string EventName { get; set; } = null!;
        public int SchemaVersion { get; set; }
        public DateTimeOffset RecordedAt { get; set; }
        public JsonElement Payload { get; set; }
    }

    private sealed class TwoPairsContext(
        DbContextOptions<TwoPairsContext> options,
        TestDatabase provider
    ) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureEventSourcingStorage<OwnedStreamRow, OwnedEventRow>(
                row => new { row.Owner, row.Id },
                row => new { row.Partition, row.EventId },
                row => new { row.Partition, row.StreamId }
            );
            modelBuilder.ConfigureEventSourcingStorage<OrderStreamRow, OrderEventRow>(
                row => row.Id,
                row => row.EventId,
                row => row.StreamId,
                new() { StreamsTable = "order_streams", EventsTable = "order_events" }
            );
            provider.MapJson(modelBuilder.Entity<OwnedEventRow>().Property(row => row.Payload));
            provider.MapJson(modelBuilder.Entity<OrderEventRow>().Property(row => row.Payload));
        }
    }

    private sealed class OrderStreamRow : IEventStreamRecord
    {
        public Guid Id { get; set; }
        public string StreamType { get; set; } = null!;
        public long Version { get; set; }
        public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();

        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
    }

    protected sealed class OrderEventRow : IStoredEventRecord
    {
        public Guid EventId { get; set; }
        public Guid StreamId { get; set; }
        public long StreamVersion { get; set; }
        public string EventName { get; set; } = null!;
        public int SchemaVersion { get; set; }
        public DateTimeOffset RecordedAt { get; set; }
        public JsonElement Payload { get; set; }
    }

    protected sealed class OwnedStreamRow : IEventStreamRecord
    {
        public string Owner { get; set; } = null!;
        public Guid Id { get; set; }
        public string StreamType { get; set; } = null!;
        public long Version { get; set; }
        public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();

        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
    }

    protected sealed class OwnedEventRow : IStoredEventRecord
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
