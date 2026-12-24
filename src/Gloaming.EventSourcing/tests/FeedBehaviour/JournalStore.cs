using System.Text.Json;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.EventSourcing.FeedBehaviour;

// A consumer's event store that writes one event per stream, with the payload and the payload
// budget the proof chooses, and the feed source over its events table.
internal sealed class JournalStore(JournalStore.Database database, JsonElement payload)
    : EventStore<JournalStore.SingleFact, object, JournalStore.StreamRow, StoredEventRecord>(
        database,
        new Mapping(payload),
        TimeProvider.System
    )
{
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

    protected override StreamRow CreateStream(Guid id) => new();

    // This store only starts streams; its aggregate cannot represent an existing one.
    protected override Task<SingleFact> LoadAggregateAsync(
        StreamRow stream,
        CancellationToken cancellationToken
    ) => throw new NotSupportedException();

    internal sealed class SingleFact(Guid id) : IEventSourcedAggregate<object>
    {
        public Guid Id => id;
        public long ExpectedVersion => 0;
        public long Version => 1;
        public IReadOnlyList<object> PendingEvents { get; } = [new object()];
    }

    internal sealed class StreamRow : IEventStreamRecord
    {
        public Guid Id { get; set; }
        public string StreamType { get; set; } = null!;
        public long Version { get; set; }
        public Guid ConcurrencyStamp { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
    }

    private sealed class Mapping(JsonElement payload)
        : EventRecordMapping<object, StreamRow, StoredEventRecord>
    {
        public override string StreamType => "proof.journal";

        public override StoredEventRecord ToRow(object fact, StreamRow stream) =>
            new()
            {
                EventName = "proof.sized",
                SchemaVersion = 1,
                Payload = payload,
            };
    }

    internal sealed class Database(
        DbContextOptions<Database> options,
        TestDatabase provider,
        int maximumPayloadBytes
    ) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model)
        {
            model.ConfigureEventSourcingStorage<StreamRow, StoredEventRecord>(
                new EventSourcingStorageOptions
                {
                    Schema = "app",
                    StreamsTable = "journal_streams",
                    EventsTable = EventsTable,
                    MaximumPayloadBytes = maximumPayloadBytes,
                }
            );
            provider.MapJson(model.Entity<StoredEventRecord>().Property(row => row.Payload));
        }
    }
}
