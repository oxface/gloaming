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

    // Read from the store's own context: another context type has its own model.
    private readonly IForeignKey _streamForeignKey;
    private readonly int _maxPayloadBytes;

    internal EventBatchEncoder(
        DbContext database,
        EventRecordMapping<TEvent, TStreamRecord, TStoredEventRecord> records,
        TimeProvider timeProvider
    )
    {
        // The parameters have the store constructor's names, which a refusal reports.
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(timeProvider);

        string streamType = records.StreamType;
        if (streamType is null)
            throw new ArgumentNullException(
                nameof(records),
                "EventRecordMapping.StreamType is null."
            );
        if (string.IsNullOrWhiteSpace(streamType))
            throw new ArgumentException("EventRecordMapping.StreamType is blank.", nameof(records));
        if (streamType.Length > EventSourcingStorageModelBuilderExtensions.MaxStreamTypeLength)
            throw new ArgumentOutOfRangeException(
                nameof(records),
                streamType.Length,
                "EventRecordMapping.StreamType is longer than "
                    + $"{EventSourcingStorageModelBuilderExtensions.MaxStreamTypeLength} characters."
            );

        _database = database;
        _mapping = records;
        _clock = timeProvider;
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
                "Map the stream's Version and ConcurrencyStamp as EF concurrency tokens."
            );
    }

    internal EncodedBatch<TStoredEventRecord> Encode(
        TStreamRecord streamRecord,
        IEventSourcedAggregate<TEvent> aggregate,
        CancellationToken token
    )
    {
        // The store checked the aggregate against its observation and that there are pending events.
        var events = aggregate.PendingEvents.ToArray();
        long nextVersion = checked(streamRecord.Version + events.Length);
        if (aggregate.Version != nextVersion)
            throw new InvalidOperationException(
                "The aggregate version must include exactly its pending events."
            );

        // A loaded header must be UTC, so a clock with another offset is converted here.
        DateTimeOffset recordedAt = _clock.GetUtcNow().ToUniversalTime();
        // A writer whose clock trails the stream's last append records that time instead, so
        // recorded times never decrease within a stream however the writers' clocks differ.
        if (streamRecord.Version > 0 && recordedAt < streamRecord.UpdatedAt)
            recordedAt = streamRecord.UpdatedAt;
        if (recordedAt < DateTimeOffset.UnixEpoch)
            throw new InvalidOperationException(
                "The store's TimeProvider returned a time before 1970-01-01 UTC, which a version 7 "
                    + "event id can't carry."
            );

        var streamKey = _streamForeignKey.PrincipalKey;
        object?[] keyValues = streamKey
            .Properties.Select(property => property.PropertyInfo!.GetValue(streamRecord))
            .ToArray();
        if (keyValues.Any(value => value is null))
            throw new InvalidOperationException(
                "CreateStream returned a header without its complete primary key."
            );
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
        // which the SQLite committed feed requires.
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

            var row = _mapping.ToRow(events[index], streamRecord)
                ?? throw new InvalidOperationException("EventRecordMapping.ToRow returned null.");
            if (!uniqueRows.Add(row) || _database.Entry(row).State != EntityState.Detached)
                throw new InvalidOperationException(
                    "Event mapping must return a fresh detached row for each event."
                );

            if (string.IsNullOrWhiteSpace(row.EventName))
                throw RefusedRow("a blank EventName");
            if (
                row.EventName.Length > EventSourcingStorageModelBuilderExtensions.MaxEventNameLength
            )
                throw RefusedRow(
                    $"an EventName longer than {EventSourcingStorageModelBuilderExtensions.MaxEventNameLength} characters"
                );
            if (row.SchemaVersion < 1)
                throw RefusedRow("a SchemaVersion below 1");
            if (row.Payload.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
                throw RefusedRow("no JSON payload");

            row.EventId = ids[index];
            row.StreamId = streamRecord.Id;
            row.StreamVersion = checked(streamRecord.Version + index + 1);
            row.RecordedAt = recordedAt;
            // Admission copies the payload out of the mapping's JsonDocument and keeps it readable
            // by the committed feed; a refused event fails the batch before anything is tracked.
            JsonAdmission.AdmitSize(row.Payload, "event payload", _maxPayloadBytes);

            row.Payload = JsonAdmission.Admit(row.Payload, "event payload");

            if (
                !keyValues.SequenceEqual(
                    _streamForeignKey.Properties.Select(property =>
                        property.PropertyInfo!.GetValue(row)
                    )
                )
            )
                throw RefusedRow("a stream key that differs from the header's");

            rows.Add(row);
        }

        return new(rows.ToArray(), nextVersion, recordedAt);
    }

    private static InvalidOperationException RefusedRow(string fault) =>
        new($"EventRecordMapping.ToRow returned a row with {fault}.");

    private static bool IsVersioningToken(IEntityType stream, string property) =>
        stream.FindProperty(property)
            is { IsConcurrencyToken: true, ValueGenerated: ValueGenerated.Never };
}
