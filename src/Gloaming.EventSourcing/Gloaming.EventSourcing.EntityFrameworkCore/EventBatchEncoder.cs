using System.Text.Json;
using Gloaming.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Gloaming.EventSourcing.EntityFrameworkCore;

internal sealed class EventBatchEncoder<TEvent, TStreamRecord, TStoredEventRecord>
    where TEvent : class
    where TStreamRecord : class, IEventStreamRecord
    where TStoredEventRecord : class, IStoredEventRecord
{
    private readonly DbContext _database;
    private readonly EventRecordMapping<TEvent, TStreamRecord, TStoredEventRecord> _mapping;
    private readonly TimeProvider _clock;

    // Resolved from the store's own context when the store binds it, never cached beyond that: a
    // context's model is fixed, and another context or context type brings its own.
    private readonly IForeignKey _streamForeignKey;
    private readonly int _maxPayloadBytes;

    internal EventBatchEncoder(
        DbContext database,
        EventRecordMapping<TEvent, TStreamRecord, TStoredEventRecord> mapping,
        TimeProvider clock
    )
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(mapping);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentException.ThrowIfNullOrWhiteSpace(mapping.StreamType);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(
            mapping.StreamType.Length,
            EventSourcingStorageModelBuilderExtensions.MaxStreamTypeLength
        );
        _database = database;
        _mapping = mapping;
        _clock = clock;
        _streamForeignKey = StreamModel.StreamForeignKey(
            database.Model,
            typeof(TStreamRecord),
            typeof(TStoredEventRecord)
        );
        _maxPayloadBytes = EventSourcingStorageModelBuilderExtensions.PayloadBudget(
            database.Model.FindEntityType(typeof(TStoredEventRecord))
        );
        var stream = database.Model.FindEntityType(typeof(TStreamRecord))!;
        if (
            !IsVersioningToken(stream, nameof(IEventStreamRecord.Version))
            || !IsVersioningToken(stream, nameof(IEventStreamRecord.ConcurrencyStamp))
        )
            throw new InvalidOperationException(
                "Map the native stream version and concurrency stamp tokens."
            );
    }

    internal EncodedBatch<TStoredEventRecord> Encode(
        TStreamRecord streamRecord,
        IEventSourcedAggregate<TEvent> aggregate,
        CancellationToken token
    )
    {
        // The store checked the aggregate against its observation and that there are pending facts.
        var events = aggregate.PendingEvents.ToArray();
        long nextVersion = checked(streamRecord.Version + events.Length);
        if (aggregate.Version != nextVersion)
            throw new InvalidOperationException(
                "The aggregate version must include exactly its pending facts."
            );

        // A loaded header must be UTC, so a clock with another offset is converted here.
        DateTimeOffset recordedAt = _clock.GetUtcNow().ToUniversalTime();
        // A writer whose clock trails the stream's last append records that time instead, so
        // recorded times never decrease within a stream however the writers' clocks differ.
        if (streamRecord.Version > 0 && recordedAt < streamRecord.UpdatedAt)
            recordedAt = streamRecord.UpdatedAt;

        var streamKey = _streamForeignKey.PrincipalKey;
        object?[] keyValues = streamKey
            .Properties.Select(property => property.PropertyInfo!.GetValue(streamRecord))
            .ToArray();
        if (keyValues.Any(value => value is null))
            throw new ArgumentException("Supply the complete stream primary key.");
        if (
            _database
                .ChangeTracker.Entries<TStreamRecord>()
                .Any(entry =>
                    keyValues.SequenceEqual(InlineStateMetadata.Values(entry, streamKey.Properties))
                )
        )
            throw new InvalidOperationException("Use an untracked stream observation once.");

        // Version 7 ids carry the recorded millisecond, which every event of one append shares.
        // EF orders a save's inserts into one table by key, so the ids are sorted before they are
        // assigned in version order: a capture trigger then sees a stream's rows in version order,
        // which the SQLite committed feed requires. A recorded time before the Unix epoch throws
        // here, before anything is tracked.
        Guid[] ids = new Guid[events.Length];
        for (int index = 0; index < ids.Length; index++)
            ids[index] = Guid.CreateVersion7(recordedAt);

        Array.Sort(ids);

        var rows = new List<TStoredEventRecord>();
        var uniqueRows = new HashSet<TStoredEventRecord>(ReferenceEqualityComparer.Instance);
        for (int index = 0; index < events.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(events[index]);

            var row = _mapping.ToRow(events[index], streamRecord);
            ArgumentNullException.ThrowIfNull(row);
            if (!uniqueRows.Add(row) || _database.Entry(row).State != EntityState.Detached)
                throw new InvalidOperationException(
                    "Event mapping must return a fresh detached row for each fact."
                );

            ArgumentException.ThrowIfNullOrWhiteSpace(row.EventName);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(
                row.EventName.Length,
                EventSourcingStorageModelBuilderExtensions.MaxEventNameLength
            );
            ArgumentOutOfRangeException.ThrowIfLessThan(row.SchemaVersion, 1);
            if (row.Payload.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
                throw new ArgumentException("Supply a nonnull JSON event payload.");

            row.EventId = ids[index];
            row.StreamId = streamRecord.Id;
            row.StreamVersion = checked(streamRecord.Version + index + 1);
            row.RecordedAt = recordedAt;
            // Own the JSON lifetime independently of the mapping's originating JsonDocument.
            // Admission keeps every appended payload readable by the committed feed and other
            // retained readers; a rejected fact fails the batch before anything is tracked.
            JsonAdmission.AdmitSize(row.Payload, "event payload", _maxPayloadBytes);
            row.Payload = JsonAdmission.Admit(row.Payload, "event payload");

            if (
                !keyValues.SequenceEqual(
                    _streamForeignKey.Properties.Select(property =>
                        property.PropertyInfo!.GetValue(row)
                    )
                )
            )
                throw new ArgumentException("The envelope must match the complete stream key.");

            rows.Add(row);
        }

        return new(rows.ToArray(), nextVersion, recordedAt);
    }

    private static bool IsVersioningToken(IEntityType stream, string property) =>
        stream.FindProperty(property)
            is { IsConcurrencyToken: true, ValueGenerated: ValueGenerated.Never };
}

internal sealed record EncodedBatch<TStoredEventRecord>(
    TStoredEventRecord[] Rows,
    long NextVersion,
    DateTimeOffset RecordedAt
);
