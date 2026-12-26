namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>The consumer's encoding of events into stored event rows for one stream type.</summary>
/// <typeparam name="TEvent">The type that the events share.</typeparam>
/// <typeparam name="TStreamRecord">The mapped stream header.</typeparam>
/// <typeparam name="TStoredEventRecord">The mapped event row.</typeparam>
public abstract class EventRecordMapping<TEvent, TStreamRecord, TStoredEventRecord>
    where TEvent : class
    where TStreamRecord : class, IEventStreamRecord
    where TStoredEventRecord : class, IStoredEventRecord
{
    /// <summary>The value that marks this store's streams in the header's stream type column, at
    /// most 100 characters.</summary>
    /// <remarks>It is stored, so it stays the same for the life of the streams.</remarks>
    public abstract string StreamType { get; }

    /// <summary>Returns a new, untracked row with an event's name, schema version, payload and
    /// ownership columns.</summary>
    /// <remarks>The append sets <see cref="IStoredEventRecord.EventId"/>,
    /// <see cref="IStoredEventRecord.StreamId"/>, <see cref="IStoredEventRecord.StreamVersion"/>
    /// and <see cref="IStoredEventRecord.RecordedAt"/>, and the row's stream key must then equal
    /// the header's. Don't keep or change the row afterwards.</remarks>
    /// <param name="eventData">The event.</param>
    /// <param name="observedStream">The header of the stream that the event is appended to.</param>
    /// <returns>A new row for this event, which the context does not track.</returns>
    public abstract TStoredEventRecord ToRow(TEvent eventData, TStreamRecord observedStream);
}
