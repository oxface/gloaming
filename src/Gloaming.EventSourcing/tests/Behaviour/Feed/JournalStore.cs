using System.Text.Json;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.EventSourcing.FeedBehaviour;

// A consumer's event store whose events are the payloads that the proof chooses, up to 16 MiB each,
// and the feed source over its events table. An event's name refers to a row of its own table; a
// fact that is a string is an event of that name.
public sealed class JournalStore(JournalStore.Database database)
    : EventStore<JournalStore.Facts, object, JournalStore.StreamRow, StoredEventRecord>(
        database,
        new Mapping(),
        TimeProvider.System
    )
{
    public const int MaxPayloadBytes = 16 * 1024 * 1024;
    public const string SizedKind = "proof.sized";
    private const string EventsTable = "journal_events";

    public static EventFeedSource Source(string schema) =>
        new(
            "journal",
            schema,
            EventsTable,
            [
                new("event_id", EventFeedColumnType.Uuid),
                new("stream_id", EventFeedColumnType.Uuid),
                new("stream_version", EventFeedColumnType.WholeNumber),
                new("event_name", EventFeedColumnType.Text),
                new("schema_version", EventFeedColumnType.WholeNumber),
                new("recorded_at", EventFeedColumnType.Timestamp),
                new("payload", EventFeedColumnType.Json),
            ],
            ["stream_id"],
            "stream_version",
            ["event_id"]
        );

    // The event store's tables with an installed feed over them.
    public static async Task<string> CreateAsync(FeedHarness harness)
    {
        string connection = await harness.CreateAsync(install: false);
        await using var database = Open(harness, connection);
        await harness.SqlAsync(connection, database.Database.GenerateCreateScript());
        await harness.InstallAsync(connection, [Source(harness.SourceSchema)]);
        database.Add(new Kind { Name = SizedKind });
        await database.SaveChangesAsync(TestContext.Current.CancellationToken);
        return connection;
    }

    // Appends the facts in one save, which also adds the kind if there is one.
    public static async Task AppendAsync(
        FeedHarness harness,
        string connection,
        Guid id,
        IEnumerable<object> facts,
        Kind? added = null,
        bool savedFirst = false
    )
    {
        var token = TestContext.Current.CancellationToken;
        await using var database = Open(harness, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(token);
        if (added is not null)
            database.Add(added);

        if (savedFirst)
            await database.SaveChangesAsync(token);

        var store = new JournalStore(database);
        var stream = await store.GetForWritingAsync(id, cancellationToken: token) ?? new(id, 0);
        stream.Pending.AddRange(facts);
        await store.AppendAsync(stream, token);
        await database.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
    }

    private static Database Open(FeedHarness harness, string connection) =>
        new(
            harness.Database.Use(new DbContextOptionsBuilder<Database>(), connection).Options,
            harness.Database
        );

    protected override StreamRow CreateStream(Guid id) => new();

    protected override Task<Facts> LoadAggregateAsync(
        StreamRow stream,
        CancellationToken cancellationToken
    ) => Task.FromResult(new Facts(stream.Id, stream.Version));

    public sealed class Facts(Guid id, long version) : IEventSourcedAggregate<object>
    {
        public Guid Id => id;
        public long ExpectedVersion => version;
        public long Version => version + Pending.Count;
        public IReadOnlyList<object> PendingEvents => Pending;
        public List<object> Pending { get; } = [];
    }

    public sealed class Kind
    {
        public string Name { get; set; } = null!;
    }

    public sealed class StreamRow : IEventStreamRecord
    {
        public Guid Id { get; set; }
        public string StreamType { get; set; } = null!;
        public long Version { get; set; }
        public Guid ConcurrencyStamp { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
    }

    private sealed class Mapping : EventRecordMapping<object, StreamRow, StoredEventRecord>
    {
        public override string StreamType => "proof.journal";

        public override StoredEventRecord ToRow(object fact, StreamRow stream) =>
            new()
            {
                EventName = fact as string ?? SizedKind,
                SchemaVersion = 1,
                Payload = fact is JsonElement payload
                    ? payload
                    : JsonSerializer.SerializeToElement(0),
            };
    }

    public sealed class Database(DbContextOptions<Database> options, TestDatabase provider)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureEventSourcingStorage<StreamRow, StoredEventRecord>(
                new EventSourcingStorageOptions
                {
                    Schema = "app",
                    StreamsTable = "journal_streams",
                    EventsTable = EventsTable,
                    MaxPayloadBytes = JournalStore.MaxPayloadBytes,
                }
            );
            modelBuilder.Entity<Kind>().ToTable("journal_kinds", "app").HasKey(row => row.Name);
            modelBuilder
                .Entity<StoredEventRecord>()
                .HasOne<Kind>()
                .WithMany()
                .HasForeignKey(row => row.EventName);
            provider.MapJson(modelBuilder.Entity<StoredEventRecord>().Property(row => row.Payload));
        }
    }
}
