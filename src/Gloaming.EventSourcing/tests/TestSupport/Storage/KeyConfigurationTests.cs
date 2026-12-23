using System.Text.Json;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Gloaming.EventSourcing.TestSupport.Storage;

// OwnershipPrefixTests in EventSourcing.Tests has the key mappings that need only a model.
public abstract class KeyConfigurationTests(TestDatabase provider)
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

    [Fact]
    public void CheckConstraints_AfterASecondCallWithOtherTables_AreThoseOfTheSecondCall()
    {
        var (twice, alone) = TwiceAndSecondAlone(
            model =>
                Plain(
                    model,
                    new() { StreamsTable = "first_streams", EventsTable = "first_events" }
                ),
            model => Plain(model, new())
        );

        Assert.Equal(
            ["ck_event_streams_version", "ck_events_schema_version", "ck_events_stream_version"],
            CheckNames(twice)
        );
        Assert.Equal(Describe(alone), Describe(twice));
    }

    [Fact]
    public void Keys_ChangedFromPlainToTenantByASecondCall_AreRefused() =>
        Assert.Throws<InvalidOperationException>(() =>
            Build(model =>
            {
                Plain(model, new());
                Owned(model);
            })
        );

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Model_AfterAnEqualSecondCall_IsThatOfOneCall(bool tenantKeys)
    {
        Action<ModelBuilder> call = tenantKeys
            ? Owned
            : model => Plain(model, new() { MaximumPayloadBytes = 5000 });

        var (twice, alone) = TwiceAndSecondAlone(call, call);

        Assert.Equal(CheckNames(alone), CheckNames(twice));
        Assert.Equal(Describe(alone), Describe(twice));
    }

    private static void Plain(ModelBuilder model, EventSourcingStorageOptions options) =>
        model.ConfigureEventSourcingStorage<OwnedStream, OwnedEvent>(options);

    private static void Owned(ModelBuilder model) =>
        model.ConfigureEventSourcingStorage<OwnedStream, OwnedEvent>(
            row => new { row.Owner, row.Id },
            row => new { row.Partition, row.EventId },
            row => new { row.Partition, row.StreamId }
        );

    private (IModel Twice, IModel Alone) TwiceAndSecondAlone(
        Action<ModelBuilder> first,
        Action<ModelBuilder> second
    ) =>
        (
            Build(model =>
            {
                first(model);
                second(model);
            }),
            Build(second)
        );

    private IModel Build(Action<ModelBuilder> configure)
    {
        var options = provider
            .Use(new DbContextOptionsBuilder<ConfiguredContext>(), provider.UnreachableConnection)
            .ReplaceService<IModelCacheKeyFactory, ConfigurationCacheKey>()
            .Options;
        using var database = new ConfiguredContext(options, configure, provider);
        return database.GetService<IDesignTimeModel>().Model;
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
            provider.MapJson(modelBuilder.Entity<OwnedEvent>().Property(row => row.Payload));
        }
    }

    // One model per configuration, although they share a context type.
    private sealed class ConfigurationCacheKey : IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime) =>
            (((ConfiguredContext)context).Configure, designTime);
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
