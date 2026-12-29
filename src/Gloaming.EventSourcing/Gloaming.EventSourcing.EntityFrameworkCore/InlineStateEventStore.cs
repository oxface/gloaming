using Microsoft.EntityFrameworkCore;

namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>An event store that keeps the aggregate's current state in one row per stream.</summary>
/// <remarks>
/// A load reads the stream header and the state row together and replays no events. An append
/// writes the new state in the same save as the events. State that is missing, or whose version or
/// recorded time differs from the header's, fails the load with <see cref="InvalidDataException"/>.
/// </remarks>
/// <typeparam name="TAggregate">The consumer's aggregate.</typeparam>
/// <typeparam name="TEvent">The type its events share.</typeparam>
/// <typeparam name="TStreamRecord">The mapped stream header.</typeparam>
/// <typeparam name="TStoredEventRecord">The mapped event row.</typeparam>
/// <typeparam name="TInlineStateRecord">The mapped state row, one per complete stream key.</typeparam>
public abstract class InlineStateEventStore<
    TAggregate,
    TEvent,
    TStreamRecord,
    TStoredEventRecord,
    TInlineStateRecord
> : EventStore<TAggregate, TEvent, TStreamRecord, TStoredEventRecord>
    where TAggregate : class, IEventSourcedAggregate<TEvent>
    where TEvent : class
    where TStreamRecord : class, IEventStreamRecord
    where TStoredEventRecord : class, IStoredEventRecord
    where TInlineStateRecord : class, IInlineStateRecord
{
    private readonly AggregateStateMapping<TAggregate, TInlineStateRecord> _mapping;
    private readonly InlineStateReader<TStreamRecord, TInlineStateRecord> _reader;
    private readonly InlineStateWriter<TStreamRecord, TInlineStateRecord> _writer;

    // The state row read with each stream's header; null for a stream that has none.
    private readonly Dictionary<Guid, TInlineStateRecord?> _observedStates = [];

    /// <summary>Binds the context, the event and state mappings and the append clock of a
    /// store.</summary>
    /// <param name="database">The consumer's context, which maps all three row types.</param>
    /// <param name="records">Encodes events and names the stream type.</param>
    /// <param name="mapping">Converts between the state row and the aggregate.</param>
    /// <param name="timeProvider">Supplies each append's recorded time.</param>
    /// <exception cref="ArgumentException">The mapping's stream type is blank or longer than 100
    /// characters.</exception>
    /// <exception cref="InvalidOperationException">The model does not map the row types as the
    /// store requires.</exception>
    protected InlineStateEventStore(
        DbContext database,
        EventRecordMapping<TEvent, TStreamRecord, TStoredEventRecord> records,
        AggregateStateMapping<TAggregate, TInlineStateRecord> mapping,
        TimeProvider timeProvider
    )
        : base(database, records, timeProvider)
    {
        ArgumentNullException.ThrowIfNull(mapping);

        _mapping = mapping;
        _reader = new(database);
        _writer = new(database, _reader.StreamForeignKey);
    }

    /// <summary>Restores the aggregate from the state row that was read with the header.</summary>
    /// <param name="stream">The untracked header of the stream to load.</param>
    /// <param name="cancellationToken">Not used: the row is already read.</param>
    /// <returns>The aggregate that the state mapping restores.</returns>
    /// <exception cref="InvalidDataException">The state row is missing, its version or recorded
    /// time differs from the header's, or the state mapping's <c>ToAggregate</c> returned
    /// null.</exception>
    protected sealed override Task<TAggregate> LoadAggregateAsync(
        TStreamRecord stream,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(stream);

        var state = _observedStates.GetValueOrDefault(stream.Id);
        _reader.ValidateSnapshot(stream, state);

        return Task.FromResult(
            _mapping.ToAggregate(state!)
                ?? throw new InvalidDataException(
                    "AggregateStateMapping.ToAggregate returned null."
                )
        );
    }

    private protected sealed override async Task<TStreamRecord?> FindStreamAsync(
        Guid id,
        CancellationToken cancellationToken
    )
    {
        var (stream, state) = await _reader.FindWithStreamAsync(id, cancellationToken);
        _observedStates[id] = state;
        return stream;
    }

    private protected sealed override Action EncodeInlineState(
        TStreamRecord stream,
        TAggregate aggregate,
        long version,
        DateTimeOffset recordedAt
    )
    {
        var observed = _observedStates[stream.Id];
        var candidate = _mapping.ToRow(aggregate);
        _writer.PopulateMetadata(stream, observed, candidate, version, recordedAt);
        return () => _writer.AddOrUpdate(observed, candidate);
    }
}
