using System.Text.Json;
using Gloaming.EventSourcing.CounterStorage;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using StoredEventRecord = Gloaming.EventSourcing.CounterStorage.StoredEventRecord;

namespace Gloaming.EventSourcing.EventStoreBehaviour.Storage;

// The seeded counter and the store that the append classes share.
public abstract class AppendProof(TestDatabase provider)
{
    protected TestDatabase Provider => provider;

    protected static CancellationToken Token => TestContext.Current.CancellationToken;
    protected static DateTimeOffset RecordedAt => DemoData.RecordedAt;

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

    protected static AggregateProposal Proposal(Guid id, long expected, int[] amounts) =>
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
        JsonElement? secondPayload = null,
        string streamType = "proof.counter"
    ) : EventRecordMapping<AmountFact, EventStreamRecord, StoredEventRecord>
    {
        private StoredEventRecord? _reused;
        public InvalidDataException Failure { get; } =
            new("The consumer encoder rejected the later event.");
        public override string StreamType => streamType;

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
                return _reused ??= row;

            if (fact.Amount == 2)
            {
                if (fault == "null-row")
                    return null!;

                if (fault == "long-name")
                    row.EventName = new string('n', 201);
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
}
