using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Gloaming.Events.History;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>Explicit full replay into one inline aggregate, saved in the caller's transaction; commit remains caller-owned.</summary>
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

    /// <summary>Binds native storage, stream discriminator, consumer aggregate mapping and independent history loading; owns no transaction.</summary>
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

    /// <summary>Reconstructs consumer aggregate state from the captured ordered events using deterministic, effect-free historical evolution.</summary>
    protected abstract TAggregate Rehydrate(
        TStreamRecord observedStream,
        IReadOnlyList<TEvent> events
    );

    /// <summary>Replays one captured stream and saves its inline-state repair in the caller's transaction; the caller commits.</summary>
    /// <remarks>
    /// Call in a context that tracks no entities, inside a transaction begun through it. The
    /// rebuild stages only the stream header and inline state, saves the context, then stops
    /// tracking both. A failed
    /// rebuild leaves its rows tracked: discard the context and transaction.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The context has no open transaction, or it
    /// tracks entities; nothing is read.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the rebuild completed.
    /// The exception of EF or the driver, if there was one, is the inner exception, and so is a refusal
    /// of a save guard after the cancellation. SQLite doesn't interrupt a wait for a lock: there the
    /// call ends only when the lock is released or the command timeout passes.</exception>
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
        // The reader repeated this observation of the header and the state row's metadata, so no
        // append committed between them: ahead state is corruption. Repair never decodes the old
        // body.
        if (persistedStateRow is not null && persistedStateRow.Version > observedStream.Version)
            throw new InvalidDataException("Rebuild state cannot be ahead of its captured stream.");

        var prefix = CapturedPrefix.Capture(observedStream, observedStream.Version);
        var replayedEvents = (
            await _historyReader.ReadAsync(observedStream, cancellationToken: cancellationToken)
        ).ToArray();
        foreach (var replayedEvent in replayedEvents)
        {
            ArgumentNullException.ThrowIfNull(replayedEvent);
            ArgumentNullException.ThrowIfNull(replayedEvent.Event);
        }

        // The built-in reader has validated this prefix; repeat it here because an independently
        // implemented reader may not have, before consumer evolution sees any facts.
        prefix.Validate(
            replayedEvents
                .Select(replayedEvent => new HistoryPosition(
                    replayedEvent.StreamVersion,
                    replayedEvent.RecordedAt
                ))
                .ToArray()
        );

        // Reuse historical evolution, without producing pending events or re-running command eligibility.
        var domainEvents = replayedEvents.Select(replayedEvent => replayedEvent.Event).ToArray();
        var rebuiltAggregate = Rehydrate(observedStream, domainEvents);
        if (
            rebuiltAggregate is null
            || rebuiltAggregate.Id != id
            || rebuiltAggregate.ExpectedVersion != observedStream.Version
            || rebuiltAggregate.Version != observedStream.Version
            || rebuiltAggregate.PendingEvents.Count != 0
        )
            throw new InvalidDataException(
                "Rebuilt aggregate must represent exactly the captured head without pending facts."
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
        await CallerCancellation.AwaitAndTranslateAsync(
            _database.SaveChangesAsync(cancellationToken),
            cancellationToken
        );
        _database.Entry(observedStream).State = EntityState.Detached;
        _database.Entry(state).State = EntityState.Detached;
        return new(observedStream.Version, observedStream.UpdatedAt);
    }
}
