using Gloaming.AdoNet.StorageAuthoring;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Gloaming.Events.History;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>Rebuilds one aggregate's inline state by replaying all its stored events, in the
/// caller's transaction.</summary>
/// <remarks>The caller commits.</remarks>
/// <typeparam name="TAggregate">The aggregate.</typeparam>
/// <typeparam name="TEvent">The type that its events share.</typeparam>
/// <typeparam name="TStreamRecord">The mapped stream header.</typeparam>
/// <typeparam name="TInlineStateRecord">The mapped state row, one per complete stream
/// key.</typeparam>
public abstract class AggregateRebuilder<TAggregate, TEvent, TStreamRecord, TInlineStateRecord>
    : IAggregateRebuilder<TAggregate>
    where TAggregate : class, IEventSourcedAggregate<TEvent>
    where TEvent : class
    where TStreamRecord : class, IEventStreamRecord
    where TInlineStateRecord : class, IInlineStateRecord
{
    private readonly DbContext _database;
    private readonly string _streamType;
    private readonly IEventHistoryReader<TEvent, TStreamRecord> _historyReader;
    private readonly AggregateStateMapping<TAggregate, TInlineStateRecord> _stateMapping;
    private readonly InlineStateReader<TStreamRecord, TInlineStateRecord> _reader;
    private readonly InlineStateWriter<TStreamRecord, TInlineStateRecord> _writer;

    /// <summary>Binds the context, stream type, state mapping and history reader of a
    /// rebuilder.</summary>
    /// <param name="database">The consumer's context, which maps the header and the state
    /// row.</param>
    /// <param name="streamType">The stream type of the streams to rebuild.</param>
    /// <param name="stateMapping">Converts the rebuilt aggregate to the state row.</param>
    /// <param name="historyReader">Reads and decodes a stream's events.</param>
    /// <exception cref="ArgumentException">The stream type is blank.</exception>
    /// <exception cref="InvalidOperationException">The model does not map the row types as the
    /// rebuilder requires.</exception>
    protected AggregateRebuilder(
        DbContext database,
        string streamType,
        AggregateStateMapping<TAggregate, TInlineStateRecord> stateMapping,
        IEventHistoryReader<TEvent, TStreamRecord> historyReader
    )
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(stateMapping);
        ArgumentNullException.ThrowIfNull(historyReader);
        ArgumentException.ThrowIfNullOrWhiteSpace(streamType);

        _database = database;
        _streamType = streamType;
        _stateMapping = stateMapping;
        _historyReader = historyReader;
        _reader = new(database);
        _writer = new(database, _reader.StreamForeignKey);
    }

    /// <summary>Returns the aggregate that a stream's events produce.</summary>
    /// <remarks>It is deterministic and has no effects. The result has the stream's ID and the
    /// header's version and no pending events; otherwise <see cref="RebuildAsync"/> throws
    /// <see cref="InvalidDataException"/>.</remarks>
    /// <param name="observedStream">The stream's header.</param>
    /// <param name="events">All the stream's events, in order.</param>
    /// <returns>The aggregate, at the header's version and without pending events.</returns>
    protected abstract TAggregate Rehydrate(
        TStreamRecord observedStream,
        IReadOnlyList<TEvent> events
    );

    /// <summary>Replays a stream's events and saves the resulting inline state in the caller's
    /// transaction.</summary>
    /// <remarks>Call it in a context that tracks no entities, inside a transaction of that context.
    /// The rebuild stages only the stream header and the state row, saves the context, then stops
    /// tracking both. A failed rebuild can leave them tracked: discard the context and the
    /// transaction. The caller commits. An exception from the history reader's decoding passes
    /// unchanged; with <c>JsonEventCodec</c> that is an <c>EventDecodingException</c>.</remarks>
    /// <param name="id">The stream's ID.</param>
    /// <param name="cancellationToken">Cancels the rebuild.</param>
    /// <returns>The version and time of the rebuilt stream, or null when the stream does not
    /// exist.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The ID is empty.</exception>
    /// <exception cref="InvalidOperationException">The context has no open transaction or tracks
    /// entities, in which case nothing is read; or the state mapping returned null, a row that is
    /// already tracked or a row with a filled navigation.</exception>
    /// <exception cref="InvalidDataException">The stream header is not valid, the state row is
    /// ahead of it, the event times disagree with it, the history reader returned null or a null
    /// event, or <see cref="Rehydrate"/> returned an aggregate that does not match it or whose
    /// pending events are null or not empty.</exception>
    /// <exception cref="EventHistoryException">The stream's events have a gap, a missing or extra
    /// version, or recorded times that go back.</exception>
    /// <exception cref="DbUpdateException">The save failed, as when another writer changed the
    /// stream; <see cref="EventStreamConflicts"/> recognizes that case.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the save, or the
    /// rebuild failed after the cancellation: in EF or the driver, by a refusal of a save guard, or
    /// because the history reader or its list ended with a cancellation of another token or an
    /// exception that has a <see cref="System.Data.Common.DbException"/> in its chain. That
    /// exception is the inner one. Any other failure of the reader is thrown as it is. Roll the
    /// transaction back: the new state can already be written in it. SQLite doesn't interrupt a
    /// wait for a lock: there the call ends only when the lock is released or the command timeout
    /// passes.</exception>
    public async Task<AggregateRebuildResult?> RebuildAsync(
        Guid id,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentOutOfRangeException.ThrowIfEqual(id, Guid.Empty);
        cancellationToken.ThrowIfCancellationRequested();

        if (CallerTransaction.FindOpen(_database) is null)
            throw new InvalidOperationException(
                "A rebuild requires the caller's open transaction."
            );
        if (_database.ChangeTracker.Entries().Any())
            throw new InvalidOperationException("Rebuild in a context that tracks no entities.");

        var (observedStream, persistedStateRow) = await _reader.FindWithStreamAsync(
            id,
            cancellationToken
        );
        if (observedStream is null)
            return null;

        EventStreamValidation.ValidateExistingStream(observedStream, _streamType);
        // The reader saw the same header and state row twice, so no append committed between them
        // and a row ahead of its stream is corrupt. The old state body is never decoded.
        if (persistedStateRow is not null && persistedStateRow.Version > observedStream.Version)
            throw new InvalidDataException("Rebuild state cannot be ahead of its captured stream.");

        var prefix = CapturedPrefix.Capture(observedStream, observedStream.Version);
        // The consumer's reader can return a list that it fills only while it is read.
        var replayedEvents = await DatabaseCancellation.AwaitAndTranslateAsync(
            ReadHistoryAsync(),
            cancellationToken
        ) ?? throw new InvalidDataException("IEventHistoryReader.ReadAsync returned null.");
        if (replayedEvents.Any(replayedEvent => replayedEvent?.Event is null))
            throw new InvalidDataException("IEventHistoryReader.ReadAsync returned a null event.");

        // Checked again here, because a consumer's own history reader may not have checked.
        prefix.Validate(
            replayedEvents
                .Select(replayedEvent => new HistoryPosition(
                    replayedEvent.StreamVersion,
                    replayedEvent.RecordedAt
                ))
                .ToArray()
        );

        // The events are only replayed: no command is checked again.
        var domainEvents = replayedEvents.Select(replayedEvent => replayedEvent.Event).ToArray();
        var rebuiltAggregate = Rehydrate(observedStream, domainEvents);
        if (
            rebuiltAggregate is null
            || rebuiltAggregate.Id != id
            || rebuiltAggregate.ExpectedVersion != observedStream.Version
            || rebuiltAggregate.Version != observedStream.Version
            || rebuiltAggregate.PendingEvents is not { Count: 0 }
        )
            throw new InvalidDataException(
                "Rebuilt aggregate must represent exactly the captured head without pending events."
            );

        var candidate = _stateMapping.ToRow(rebuiltAggregate);
        _writer.PopulateMetadata(
            observedStream,
            persistedStateRow,
            candidate,
            observedStream.Version,
            observedStream.UpdatedAt
        );
        cancellationToken.ThrowIfCancellationRequested();

        // A same-version repair must invalidate writers which observed the old state.
        _database.Set<TStreamRecord>().Attach(observedStream);
        observedStream.ConcurrencyStamp = Guid.NewGuid();
        _database.Entry(observedStream).DetectChanges();
        var state = _writer.AddOrUpdate(persistedStateRow, candidate);
        await CallerCancellation.AwaitAndTranslateAsync(SaveAsync(), cancellationToken);
        _database.Entry(observedStream).State = EntityState.Detached;
        _database.Entry(state).State = EntityState.Detached;
        return new(observedStream.Version, observedStream.UpdatedAt);

        async Task<ReplayedEvent<TEvent>[]?> ReadHistoryAsync()
        {
            var history = await _historyReader.ReadAsync(
                observedStream,
                cancellationToken: cancellationToken
            );
            return history?.ToArray();
        }

        // The save is virtual, and an override can throw before it returns its task.
        async Task<int> SaveAsync() => await _database.SaveChangesAsync(cancellationToken);
    }
}
