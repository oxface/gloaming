using System.Text.Json;
using Gloaming.EventSourcing;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Gloaming.EventSourcing.EventStoreBehaviour.Storage;

// OwnershipPrefixTests in EventSourcingSqlite.Tests has the key mappings that need only a model.
public abstract class KeyConfigurationBehaviour(TestDatabase provider)
{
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

    // A row type is configured one way per model. The refused call changes nothing, so the model
    // keeps the first call's tables, check constraints and payload budget.
    [Theory]
    [InlineData("streams table")]
    [InlineData("events table")]
    [InlineData("schema")]
    [InlineData("payload budget")]
    [InlineData("plain keys")]
    [InlineData("header key")]
    [InlineData("event keys")]
    public void SecondCall_WithOtherOptionsOrKeys_IsRefusedAndChangesNothing(string other)
    {
        var options = new EventSourcingStorageOptions { MaximumPayloadBytes = 5000 };
        Action<ModelBuilder> second = other switch
        {
            "streams table" => model =>
                Owned(model, options with { StreamsTable = "other_streams" }),
            "events table" => model => Owned(model, options with { EventsTable = "other_events" }),
            "schema" => model => Owned(model, options with { Schema = "other" }),
            "payload budget" => model => Owned(model, options with { MaximumPayloadBytes = 6000 }),
            "plain keys" => model => Plain(model, options),
            "header key" => model =>
                model.ConfigureEventSourcingStorage<OwnedStream, OwnedEvent>(
                    row => new { row.StreamType, row.Id },
                    row => new { row.Partition, row.EventId },
                    row => new { row.Partition, row.StreamId },
                    options
                ),
            "event keys" => model =>
                model.ConfigureEventSourcingStorage<OwnedStream, OwnedEvent>(
                    row => new { row.Owner, row.Id },
                    row => new { row.EventName, row.EventId },
                    row => new { row.EventName, row.StreamId },
                    options
                ),
            _ => throw new ArgumentOutOfRangeException(nameof(other)),
        };
        void First(ModelBuilder model) => Owned(model, options);

        var refused = Build(model =>
        {
            First(model);
            Assert.Throws<InvalidOperationException>(() => second(model));
        });

        Assert.Equal(Describe(Build(First)), Describe(refused));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Model_AfterAnEqualSecondCall_IsThatOfOneCall(bool tenantKeys)
    {
        Action<ModelBuilder> call = tenantKeys
            ? model => Owned(model, new())
            : model => Plain(model, new() { MaximumPayloadBytes = 5000 });

        var (twice, alone) = TwiceAndFirstAlone(call, call);

        Assert.Equal(Describe(alone), Describe(twice));
    }

    // Equal means the options and key names given, however the call spells them.
    [Fact]
    public void Model_AfterAnEqualSecondCallThroughTheKeyOverload_IsThatOfOneCall()
    {
        var (twice, alone) = TwiceAndFirstAlone(
            model => model.ConfigureEventSourcingStorage<OwnedStream, OwnedEvent>(),
            model =>
                model.ConfigureEventSourcingStorage<OwnedStream, OwnedEvent>(
                    row => row.Id,
                    row => row.EventId,
                    row => row.StreamId,
                    new()
                )
        );

        Assert.Equal(Describe(alone), Describe(twice));
    }

    [Fact]
    public void StreamRowType_SharedByASecondEventRowType_IsNotRefused()
    {
        var model = Build(model =>
        {
            Plain(model, new());
            model.ConfigureEventSourcingStorage<OwnedStream, OrderEvent>(
                new() { EventsTable = "order_events" }
            );
        });

        Assert.Equal(
            [
                "ck_event_streams_version",
                "ck_events_schema_version",
                "ck_events_stream_version",
                "ck_order_events_schema_version",
                "ck_order_events_stream_version",
            ],
            CheckNames(model)
        );
    }

    [Fact]
    public void StreamRowType_GivenAnotherTableByASecondEventRowType_IsRefused() =>
        Assert.Throws<InvalidOperationException>(() =>
            Build(model =>
            {
                Plain(model, new());
                model.ConfigureEventSourcingStorage<OwnedStream, OrderEvent>(
                    new() { StreamsTable = "other_streams", EventsTable = "order_events" }
                );
            })
        );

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

    private static void Plain(ModelBuilder model, EventSourcingStorageOptions options) =>
        model.ConfigureEventSourcingStorage<OwnedStream, OwnedEvent>(options);

    private static void Owned(ModelBuilder model, EventSourcingStorageOptions options) =>
        model.ConfigureEventSourcingStorage<OwnedStream, OwnedEvent>(
            row => new { row.Owner, row.Id },
            row => new { row.Partition, row.EventId },
            row => new { row.Partition, row.StreamId },
            options
        );

    private (IModel Twice, IModel Alone) TwiceAndFirstAlone(
        Action<ModelBuilder> first,
        Action<ModelBuilder> second
    ) =>
        (
            Build(model =>
            {
                first(model);
                second(model);
            }),
            Build(first)
        );

    private IModel Build(Action<ModelBuilder> configure)
    {
        using var database = Context(provider.UnreachableConnection, configure);
        return database.GetService<IDesignTimeModel>().Model;
    }

    private ConfiguredContext Context(string connection, Action<ModelBuilder> configure)
    {
        var options = provider
            .Use(new DbContextOptionsBuilder<ConfiguredContext>(), connection)
            .ReplaceService<IModelCacheKeyFactory, ConfigurationCacheKey>()
            .Options;
        return new ConfiguredContext(options, configure, provider);
    }

    private static IEnumerable<string> CheckNames(IModel model) =>
        model
            .GetEntityTypes()
            .SelectMany(type => type.GetCheckConstraints())
            .Select(check => check.ModelName)
            .Order(StringComparer.Ordinal);

    // EF's description of the model names no check constraint, so they are listed after it.
    private static string Describe(IModel model) =>
        model.ToDebugString(MetadataDebugStringOptions.LongDefault)
        + string.Concat(
            model
                .GetEntityTypes()
                .SelectMany(type => type.GetCheckConstraints())
                .Select(check => $"\n{check.EntityType.Name} {check.ModelName}: {check.Sql}")
        );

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
