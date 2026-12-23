using System.Text.Json;
using Gloaming.EventSourcing;
using Gloaming.EventSourcing.CounterStorage;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using StoredEventRecord = Gloaming.EventSourcing.CounterStorage.StoredEventRecord;

namespace Gloaming.EventSourcing.TestSupport.Storage;

public abstract partial class AppendTests(TestDatabase provider)
{
    protected TestDatabase Provider => provider;

    protected static CancellationToken Token => TestContext.Current.CancellationToken;
    protected static DateTimeOffset RecordedAt => DemoData.RecordedAt;

    [Theory]
    [InlineData("empty")]
    [InlineData("later-encoder")]
    [InlineData("reused-row")]
    [InlineData("schema")]
    [InlineData("payload")]
    [InlineData("null-payload")]
    [InlineData("name")]
    [InlineData("aggregate-version")]
    [InlineData("expected-version")]
    [InlineData("null-fact")]
    [InlineData("cancelled")]
    public async Task FailedAppend_ForBadInputOrCancellation_TracksNothing(string fault)
    {
        string connection = await SeedAsync();
        await using var database = Database(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var mapping = new TestRecordAdapter(fault);
        var store = new AmountStore(database, new CounterClock(), records: mapping);
        var aggregate = (
            await store.GetForWritingAsync(DemoData.CounterId, cancellationToken: Token)
        )!;
        aggregate.Facts = fault == "empty" ? [] : [new(1), new(2)];
        aggregate.Version += aggregate.Facts.Length;
        if (fault == "aggregate-version")
            aggregate.Version++;
        if (fault == "expected-version")
            aggregate.ExpectedVersion++;
        if (fault == "null-fact")
            aggregate.Facts[1] = null!;
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var append = () =>
            store.AppendAsync(aggregate, fault == "cancelled" ? cancelled.Token : Token);
        if (fault == "cancelled")
            await Assert.ThrowsAsync<OperationCanceledException>(append);
        else if (fault == "later-encoder")
            Assert.Same(mapping.Failure, await Assert.ThrowsAsync<InvalidDataException>(append));
        else if (fault is "empty" or "reused-row" or "aggregate-version" or "expected-version")
            await Assert.ThrowsAsync<InvalidOperationException>(append);
        else
            await Assert.ThrowsAnyAsync<ArgumentException>(append);
        Assert.Empty(database.ChangeTracker.Entries());
        await AssertCounterAsync(connection, 2, 17);
    }

    // A row at another offset would be refused by the next load, or by the driver at the save.
    [Fact]
    public async Task AppendTime_FromAClockWithAnotherOffset_IsRecordedInUtc()
    {
        string connection = await SeedAsync();
        await using (var write = Database(connection))
        {
            await using var transaction = await write.Database.BeginTransactionAsync(Token);
            var clock = new CounterClock { Now = RecordedAt.ToOffset(TimeSpan.FromHours(1)) };
            var store = new AmountStore(write, clock);
            var aggregate = (
                await store.GetForWritingAsync(DemoData.CounterId, cancellationToken: Token)
            )!;
            aggregate.Facts = [new(3)];
            aggregate.Version++;
            var append = await store.AppendAsync(aggregate, Token);
            Assert.True(append.RecordedAt.EqualsExact(RecordedAt));
            await write.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await AssertCounterAsync(connection, 3, 20);
        await using var fresh = Database(connection);
        var stored = await fresh
            .Events.AsNoTracking()
            .SingleAsync(
                row => row.StreamId == DemoData.CounterId && row.StreamVersion == 3,
                Token
            );
        Assert.True(stored.RecordedAt.EqualsExact(RecordedAt));
    }

    [Fact]
    public async Task JsonPayload_AfterItsDocumentIsDisposed_IsStoredIntactByTheCallerSave()
    {
        string connection = await SeedAsync();
        await using (var write = Database(connection))
        {
            await using var transaction = await write.Database.BeginTransactionAsync(Token);
            var clock = new CounterClock();
            using (
                var source = JsonDocument.Parse(
                    """
                    {"amount":3,"text":"café ☕ \"quoted\"\nnext","precision":12345.67890123456789,
                     "details":{"enabled":true,"values":["first",null,{"value":7}]}}
                    """
                )
            )
            {
                var store = new AmountStore(
                    write,
                    clock,
                    records: new TestRecordAdapter(payload: source.RootElement)
                );
                var aggregate = (
                    await store.GetForWritingAsync(DemoData.CounterId, cancellationToken: Token)
                )!;
                aggregate.Facts = [new(3)];
                aggregate.Version++;
                Assert.Equal(
                    new EventAppendResult(3, RecordedAt),
                    await store.AppendAsync(aggregate, Token)
                );
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    store.AppendAsync(aggregate, Token)
                );
                Assert.Equal(1, clock.Calls);
                var entry = write.ChangeTracker.Entries<EventStreamRecord>().Single();
                Assert.Equal(2, entry.Property(row => row.Version).OriginalValue);
                Assert.NotEqual(
                    entry.Property(row => row.ConcurrencyStamp).OriginalValue,
                    entry.Entity.ConcurrencyStamp
                );
            }
            await AssertCounterAsync(connection, 2, 17);
            await write.SaveChangesAsync(Token);
            Assert.Same(transaction, write.Database.CurrentTransaction);
            await transaction.CommitAsync(Token);
        }
        await using var fresh = Database(connection);
        var stored = await fresh
            .Events.AsNoTracking()
            .SingleAsync(
                row => row.StreamId == DemoData.CounterId && row.StreamVersion == 3,
                Token
            );
        JsonElement payload = stored.Payload;
        Assert.Equal(3, payload.GetProperty("amount").GetInt32());
        Assert.Equal("café ☕ \"quoted\"\nnext", payload.GetProperty("text").GetString());
        Assert.Equal(12345.67890123456789m, payload.GetProperty("precision").GetDecimal());
        var details = payload.GetProperty("details");
        Assert.True(details.GetProperty("enabled").GetBoolean());
        var values = details.GetProperty("values");
        Assert.Equal("first", values[0].GetString());
        Assert.Equal(JsonValueKind.Null, values[1].ValueKind);
        Assert.Equal(7, values[2].GetProperty("value").GetInt32());
        await AssertCounterAsync(connection, 3, 20);
    }

    [Fact]
    public async Task StoreUse_WithoutATransactionOrWithASupersededOrUsedObservation_IsRejected()
    {
        string connection = await SeedAsync();
        await using (var write = Database(connection))
        {
            IEventStore<AggregateProposal> store = new AmountStore(write, new CounterClock());
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.GetForWritingAsync(DemoData.CounterId, cancellationToken: Token)
            );
            await using var transaction = await write.Database.BeginTransactionAsync(Token);
            var superseded = (
                await store.GetForWritingAsync(DemoData.CounterId, cancellationToken: Token)
            )!;
            Assert.Equal(2, superseded.ExpectedVersion);
            Assert.Empty(superseded.PendingEvents);
            var aggregate = (
                await store.GetForWritingAsync(DemoData.CounterId, cancellationToken: Token)
            )!;
            superseded.Version = 3;
            superseded.Facts = [new AmountFact(1)];
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.AppendAsync(superseded, Token)
            );
            Assert.Empty(write.ChangeTracker.Entries());
            aggregate.Version = 4;
            aggregate.Facts = [new AmountFact(2), new AmountFact(3)];
            Assert.Equal(
                new EventAppendResult(4, RecordedAt),
                await store.AppendAsync(aggregate, Token)
            );
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.AppendAsync(aggregate, Token)
            );
            await write.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }
        await AssertCounterAsync(connection, 4, 22);
    }

    [Fact]
    public async Task LoadedAggregate_AtAnotherVersionThanItsStream_IsRejectedWithoutTracking()
    {
        string connection = await SeedAsync();
        await using var write = Database(connection);
        await using var transaction = await write.Database.BeginTransactionAsync(Token);
        IEventStore<AggregateProposal> store = new AmountStore(
            write,
            new CounterClock(),
            wrongVersion: true
        );
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            store.GetForWritingAsync(DemoData.CounterId, cancellationToken: Token)
        );
        Assert.Empty(write.ChangeTracker.Entries());
    }

    // The counter is at version 2. A stale expectation fails the load with the core's
    // StreamVersionMismatchException, not an EF save failure, so neither an EF retry nor
    // IsStreamConflict mistakes it for a lost race; it tracks nothing and leaves nothing to
    // append. The matching one loads. A missing stream loads under a positive expectation, but
    // its creation is refused at the append.
    [Fact]
    public async Task ExpectedVersion_ThatTheStreamDoesNotHave_IsRejectedAsAVersionMismatch()
    {
        string connection = await SeedAsync();
        await using (var write = Database(connection))
        {
            await using var transaction = await write.Database.BeginTransactionAsync(Token);
            IEventStore<AggregateProposal> store = new AmountStore(write, new CounterClock());
            var stale = await Assert.ThrowsAsync<StreamVersionMismatchException>(() =>
                store.GetForWritingAsync(DemoData.CounterId, 1, Token)
            );
            Assert.Equal((1L, (long?)2), (stale.Expected, stale.Actual));
            Assert.Equal(
                "The stream was expected at version 1 but is at version 2.",
                stale.Message
            );
            Assert.Empty(write.ChangeTracker.Entries());
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.AppendAsync(Proposal(DemoData.CounterId, 2, [1]), Token)
            );

            var aggregate = await store.GetForWritingAsync(DemoData.CounterId, 2, Token);
            Assert.Equal(2, aggregate?.ExpectedVersion);

            Guid missing = Guid.NewGuid();
            Assert.Null(await store.GetForWritingAsync(missing, 1, Token));
            var absent = await Assert.ThrowsAsync<StreamVersionMismatchException>(() =>
                store.AppendAsync(Proposal(missing, 0, [1]), Token)
            );
            Assert.Equal((1L, (long?)null), (absent.Expected, absent.Actual));
            Assert.Equal(
                "The stream was expected at version 1 but does not exist.",
                absent.Message
            );
            Assert.Empty(write.ChangeTracker.Entries());
        }

        await AssertCounterAsync(connection, 2, 17);
    }

    [Fact]
    public void Store_OverAModelWithoutTheVersionToken_IsRejectedOnConstruction()
    {
        using var database = new TokenlessContext(
            provider
                .Use(
                    new DbContextOptionsBuilder<TokenlessContext>(),
                    provider.UnreachableConnection
                )
                .Options,
            provider
        );
        Assert.Throws<InvalidOperationException>(() =>
            new AmountStore(database, new CounterClock())
        );
    }

    private sealed class TokenlessContext(
        DbContextOptions<TokenlessContext> options,
        TestDatabase provider
    ) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model)
        {
            model.ConfigureEventSourcingStorage<EventStreamRecord, StoredEventRecord>();
            model
                .Entity<EventStreamRecord>()
                .Property(row => row.Version)
                .IsConcurrencyToken(false);
            provider.MapJson(model.Entity<StoredEventRecord>().Property(row => row.Payload));
        }
    }

    protected sealed class AmountStore(
        DbContext database,
        TimeProvider timeProvider,
        bool wrongVersion = false,
        TestRecordAdapter? records = null
    )
        : EventStore<AggregateProposal, AmountFact, EventStreamRecord, StoredEventRecord>(
            database,
            records ?? new TestRecordAdapter(),
            timeProvider
        )
    {
        protected override EventStreamRecord CreateStream(Guid id) => new();

        protected override Task<AggregateProposal> LoadAggregateAsync(
            EventStreamRecord stream,
            CancellationToken cancellationToken
        ) => Task.FromResult(Proposal(stream.Id, stream.Version + (wrongVersion ? 1 : 0), []));
    }

    [Fact]
    public async Task Envelope_OfAnotherOwner_IsRejectedWhileTwoOwnersMayUseOneStreamId()
    {
        string connection = await provider.CreateDatabaseAsync(Token);
        var options = provider.Use(new DbContextOptionsBuilder<OwnedContext>(), connection).Options;
        Guid id = Guid.NewGuid();
        await using (var setup = new OwnedContext(options, "alpha", provider))
            await setup.Database.EnsureCreatedAsync(Token);

        foreach (var owner in new[] { "alpha", "beta" })
        {
            await using var database = new OwnedContext(options, owner, provider);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var bad = new OwnedStore(database, "foreign");
            Assert.Null(await bad.GetForWritingAsync(id, cancellationToken: Token));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                bad.AppendAsync(Proposal(id, 0, [1]), Token)
            );
            Assert.Empty(database.ChangeTracker.Entries());
            var store = new OwnedStore(database, owner);
            Assert.Null(await store.GetForWritingAsync(id, cancellationToken: Token));
            await store.AppendAsync(Proposal(id, 0, [owner == "alpha" ? 1 : 2]), Token);
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await using var read = new OwnedContext(options, "alpha", provider);
        Assert.Equal(2, await read.Set<OwnedHeader>().IgnoreQueryFilters().CountAsync(Token));
        var rows = await read.Set<OwnedFactRecord>()
            .OrderBy(row => row.Account)
            .ToArrayAsync(Token);
        Assert.Equal(["alpha", "beta"], rows.Select(row => row.Account));
        Assert.Equal([1, 2], rows.Select(row => row.Payload.GetProperty("amount").GetInt32()));
        Assert.Equal(2, rows.Select(row => row.EventId).Distinct().Count());
    }

    private sealed class OwnedStore(OwnedContext database, string envelopeOwner)
        : EventStore<AggregateProposal, AmountFact, OwnedHeader, OwnedFactRecord>(
            database,
            new OwnedRecordAdapter(envelopeOwner),
            new CounterClock()
        )
    {
        protected override OwnedHeader CreateStream(Guid id) => new() { Owner = database.Owner };

        protected override Task<AggregateProposal> LoadAggregateAsync(
            OwnedHeader stream,
            CancellationToken cancellationToken
        ) => Task.FromResult(Proposal(stream.Id, stream.Version, []));
    }

    protected sealed record AmountFact(int Amount);

    // Deliberately mutable/custom implementation exercises the public contract's validation.
    protected sealed class AggregateProposal : IEventSourcedAggregate<AmountFact>
    {
        public Guid Id { get; set; }
        public long ExpectedVersion { get; set; }
        public long Version { get; set; }

        public AmountFact[] Facts { get; set; } = [];
        public IReadOnlyList<AmountFact> PendingEvents => Facts;
    }

    private static AggregateProposal Proposal(Guid id, long expected, int[] amounts) =>
        new()
        {
            Id = id,
            ExpectedVersion = expected,
            Version = unchecked(expected + amounts.Length),
            Facts = amounts.Select(amount => new AmountFact(amount)).ToArray(),
        };

    protected sealed class TestRecordAdapter(
        string? fault = null,
        JsonElement? payload = null,
        JsonElement? secondPayload = null
    ) : EventRecordMapping<AmountFact, EventStreamRecord, StoredEventRecord>
    {
        private StoredEventRecord? reused;
        internal InvalidDataException Failure { get; } =
            new("The consumer encoder rejected the later fact.");
        public override string StreamType => "proof.counter";

        public override StoredEventRecord ToRow(AmountFact fact, EventStreamRecord stream)
        {
            if (fault == "later-encoder" && fact.Amount == 2)
                throw Failure;
            var row = new StoredEventRecord
            {
                EventName = "proof.counter-increased",
                SchemaVersion = 1,
                Payload = payload
                    ?? JsonSerializer.SerializeToElement(new { amount = fact.Amount }),
            };
            if (fault == "reused-row")
                return reused ??= row;
            if (fact.Amount == 2)
            {
                if (secondPayload is { } second)
                    row.Payload = second;
                if (fault == "schema")
                    row.SchemaVersion = 0;
                if (fault == "payload")
                    row.Payload = default;
                if (fault == "null-payload")
                    row.Payload = JsonSerializer.SerializeToElement<object?>(null);
                if (fault == "name")
                    row.EventName = " ";
            }
            return row;
        }
    }

    private sealed class OwnedRecordAdapter(string owner)
        : EventRecordMapping<AmountFact, OwnedHeader, OwnedFactRecord>
    {
        public override string StreamType => "independent";

        public override OwnedFactRecord ToRow(AmountFact fact, OwnedHeader stream) =>
            new()
            {
                Account = owner,
                EventName = "independent",
                SchemaVersion = 1,
                Payload = JsonSerializer.SerializeToElement(new { amount = fact.Amount }),
            };
    }

    protected StorageDbContext Database(string connection) =>
        new(
            provider.Use(new DbContextOptionsBuilder<StorageDbContext>(), connection).Options,
            provider.MapJson
        );

    protected async Task<string> SeedAsync()
    {
        string connection = await provider.CreateDatabaseAsync(Token);
        await using var database = Database(connection);
        await database.Database.EnsureCreatedAsync(Token);
        DemoData.Stage(database);
        await database.SaveChangesAsync(Token);
        return connection;
    }

    protected async Task AssertCounterAsync(
        string connection,
        long version,
        int value,
        Guid? id = null
    )
    {
        await using var read = Database(connection);
        Guid identity = id ?? DemoData.CounterId;
        Assert.Equal(
            new CounterState(identity, version, value, RecordedAt),
            await new CounterReader(read).ReadAsync(identity, Token)
        );
        Assert.Equal(
            version,
            await read.Events.LongCountAsync(row => row.StreamId == identity, Token)
        );
    }

    private sealed class OwnedContext(
        DbContextOptions<OwnedContext> options,
        string owner,
        TestDatabase provider
    ) : DbContext(options)
    {
        public string Owner { get; } = owner;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureEventSourcingStorage<OwnedHeader, OwnedFactRecord>(
                row => new { row.Owner, row.Id },
                row => new { row.Account, row.EventId },
                row => new { row.Account, row.StreamId }
            );
            modelBuilder.Entity<OwnedHeader>().HasQueryFilter(row => row.Owner == Owner);
            provider.MapJson(modelBuilder.Entity<OwnedFactRecord>().Property(row => row.Payload));
        }
    }

    private sealed class OwnedHeader : IEventStreamRecord
    {
        public string Owner { get; set; } = null!;
        public Guid Id { get; set; }
        public string StreamType { get; set; } = null!;
        public long Version { get; set; }
        public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
    }

    private sealed class OwnedFactRecord : IStoredEventRecord
    {
        public string Account { get; set; } = null!;
        public Guid EventId { get; set; }
        public Guid StreamId { get; set; }
        public long StreamVersion { get; set; }
        public string EventName { get; set; } = null!;
        public int SchemaVersion { get; set; }
        public DateTimeOffset RecordedAt { get; set; }
        public JsonElement Payload { get; set; }
    }
}
