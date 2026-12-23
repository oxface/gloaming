using System.Text.Json;
using Gloaming.EventSourcing;
using Gloaming.EventSourcing.CounterStorage;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using BudgetedEnvelope = Gloaming.EventSourcing.EntityFrameworkCore.StoredEventRecord;

namespace Gloaming.EventSourcing.TestSupport.Storage;

public abstract partial class AppendTests
{
    private const int SmallBudget = 64;
    private const int ReplacedBudget = 5000;

    // An events table configured with its own payload budget: an append refuses a payload one
    // byte beyond it before anything is tracked, and appends one of exactly the budget.
    [Fact]
    public async Task Payload_AtTheEventsTableBudgetOrOneByteOver_IsAdmittedOnlyAtTheBudget()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ModelBuilder().ConfigureEventSourcingStorage<EventStreamRecord, BudgetedEnvelope>(
                new EventSourcingStorageOptions { MaximumPayloadBytes = 0 }
            )
        );
        string connection = await Provider.CreateDatabaseAsync(Token);
        await using (var setup = Database(connection))
            await setup.Database.EnsureCreatedAsync(Token);

        var options = Provider
            .Use(new DbContextOptionsBuilder<BudgetedContext>(), connection)
            .Options;
        Guid id = Guid.NewGuid();
        await using (var refused = new BudgetedContext(options, Provider))
        {
            var store = new BudgetedStore(refused, Sized(SmallBudget + 1));
            await using var transaction = await refused.Database.BeginTransactionAsync(Token);
            Assert.Null(await store.GetForWritingAsync(id, cancellationToken: Token));
            var failure = await Assert.ThrowsAsync<JsonException>(() =>
                store.AppendAsync(new SingleFact(id), Token)
            );
            Assert.Equal("The event payload exceeds 64 bytes of JSON text.", failure.Message);
            Assert.Empty(refused.ChangeTracker.Entries());
        }

        await using (var write = new BudgetedContext(options, Provider))
        {
            var store = new BudgetedStore(write, Sized(SmallBudget));
            await using var transaction = await write.Database.BeginTransactionAsync(Token);
            Assert.Null(await store.GetForWritingAsync(id, cancellationToken: Token));
            await store.AppendAsync(new SingleFact(id), Token);
            await write.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await using var read = Database(connection);
        var row = await read.Events.AsNoTracking().SingleAsync(row => row.StreamId == id, Token);
        Assert.True(JsonElement.DeepEquals(Sized(SmallBudget), row.Payload));
    }

    [Fact]
    public async Task PayloadBudget_AfterASecondCallWithTheDefault_IsTheDefault()
    {
        string connection = await Provider.CreateDatabaseAsync(Token);
        await using (var setup = Database(connection))
            await setup.Database.EnsureCreatedAsync(Token);
        var options = Provider
            .Use(new DbContextOptionsBuilder<ReconfiguredContext>(), connection)
            .Options;
        await using var write = new ReconfiguredContext(options, Provider);
        var store = new BudgetedStore(write, Sized(ReplacedBudget + 1));
        await using var transaction = await write.Database.BeginTransactionAsync(Token);
        Guid id = Guid.NewGuid();
        Assert.Null(await store.GetForWritingAsync(id, cancellationToken: Token));
        await store.AppendAsync(new SingleFact(id), Token);
        await write.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);

        await using var read = Database(connection);
        var row = await read.Events.AsNoTracking().SingleAsync(row => row.StreamId == id, Token);
        Assert.True(JsonElement.DeepEquals(Sized(ReplacedBudget + 1), row.Payload));
    }

    // ["x…x"]: exactly the given number of UTF-8 bytes of JSON text.
    private static JsonElement Sized(int bytes)
    {
        using var document = JsonDocument.Parse($"[\"{new string('x', bytes - 4)}\"]");
        return document.RootElement.Clone();
    }

    private sealed class SingleFact(Guid id) : IEventSourcedAggregate<object>
    {
        public Guid Id => id;
        public long ExpectedVersion => 0;
        public long Version => 1;
        public IReadOnlyList<object> PendingEvents { get; } = [new object()];
    }

    private sealed class BudgetedStore(DbContext database, JsonElement payload)
        : EventStore<SingleFact, object, EventStreamRecord, BudgetedEnvelope>(
            database,
            new BudgetedMapping(payload),
            new CounterClock()
        )
    {
        protected override EventStreamRecord CreateStream(Guid id) =>
            new() { Description = "Budgeted" };
    }

    private sealed class BudgetedMapping(JsonElement payload)
        : EventRecordMapping<object, EventStreamRecord, BudgetedEnvelope>
    {
        public override string StreamType => "proof.budgeted";

        public override BudgetedEnvelope ToRow(object fact, EventStreamRecord stream) =>
            new()
            {
                EventName = "proof.sized",
                SchemaVersion = 1,
                Payload = payload,
            };
    }

    private sealed class BudgetedContext(
        DbContextOptions<BudgetedContext> options,
        TestDatabase provider
    ) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model)
        {
            model.ConfigureEventSourcingStorage<EventStreamRecord, BudgetedEnvelope>(
                new EventSourcingStorageOptions
                {
                    Schema = "journal",
                    StreamsTable = "streams",
                    EventsTable = "facts",
                    MaximumPayloadBytes = SmallBudget,
                }
            );
            model
                .Entity<EventStreamRecord>()
                .Property(row => row.Description)
                .HasColumnName("description")
                .HasMaxLength(128);
            provider.MapJson(model.Entity<BudgetedEnvelope>().Property(row => row.Payload));
        }
    }

    private sealed class ReconfiguredContext(
        DbContextOptions<ReconfiguredContext> options,
        TestDatabase provider
    ) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model)
        {
            var tables = new EventSourcingStorageOptions
            {
                Schema = "journal",
                StreamsTable = "streams",
                EventsTable = "facts",
            };
            model.ConfigureEventSourcingStorage<EventStreamRecord, BudgetedEnvelope>(
                tables with
                {
                    MaximumPayloadBytes = ReplacedBudget,
                }
            );
            model.ConfigureEventSourcingStorage<EventStreamRecord, BudgetedEnvelope>(tables);
            model
                .Entity<EventStreamRecord>()
                .Property(row => row.Description)
                .HasColumnName("description")
                .HasMaxLength(128);
            provider.MapJson(model.Entity<BudgetedEnvelope>().Property(row => row.Payload));
        }
    }
}
