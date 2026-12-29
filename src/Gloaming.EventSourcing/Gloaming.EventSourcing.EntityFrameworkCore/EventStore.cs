using Gloaming.AdoNet.StorageAuthoring;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>An event store that loads a stream for writing and adds new events against its
/// version.</summary>
/// <remarks>Derive from it directly for a raw stream, whose aggregate is loaded from the stream's
/// events. A store that keeps the aggregate's current state in one row per stream derives from
/// <see cref="InlineStateEventStore{TAggregate, TEvent, TStreamRecord, TStoredEventRecord, TInlineStateRecord}"/>.</remarks>
/// <typeparam name="TAggregate">The aggregate.</typeparam>
/// <typeparam name="TEvent">The type that its events share.</typeparam>
/// <typeparam name="TStreamRecord">The mapped stream header.</typeparam>
/// <typeparam name="TStoredEventRecord">The mapped event row.</typeparam>
public abstract class EventStore<TAggregate, TEvent, TStreamRecord, TStoredEventRecord>
    : IEventStore<TAggregate>
    where TAggregate : class, IEventSourcedAggregate<TEvent>
    where TEvent : class
    where TStreamRecord : class, IEventStreamRecord
    where TStoredEventRecord : class, IStoredEventRecord
{
    private readonly DbContext _database;
    private readonly EventBatchEncoder<TEvent, TStreamRecord, TStoredEventRecord> _encoder;
    private readonly string _streamType;
    private readonly Dictionary<Guid, StreamWriteObservation> _loadedStreams = [];

    /// <summary>Binds the context, event mapping and append clock of a store.</summary>
    /// <param name="database">The consumer's context, which maps both row types.</param>
    /// <param name="records">Encodes events and names the stream type.</param>
    /// <param name="timeProvider">Supplies each append's recorded time.</param>
    /// <exception cref="ArgumentException">The mapping's stream type is blank or longer than 100
    /// characters.</exception>
    /// <exception cref="InvalidOperationException">The model does not map the row types as the
    /// store requires.</exception>
    protected EventStore(
        DbContext database,
        EventRecordMapping<TEvent, TStreamRecord, TStoredEventRecord> records,
        TimeProvider timeProvider
    )
    {
        _encoder = new(database, records, timeProvider);
        _database = database;
        _streamType = records.StreamType;
    }

    /// <summary>Returns a new header for a stream that does not exist, with the consumer's
    /// ownership and other columns set.</summary>
    /// <remarks>The store sets its ID and stream type, and the append sets its version, times and
    /// concurrency stamp. The header must be untracked and have version zero.</remarks>
    /// <param name="id">The stream's ID.</param>
    /// <returns>A new, untracked header at version zero.</returns>
    protected abstract TStreamRecord CreateStream(Guid id);

    /// <summary>Loads the aggregate of an existing stream at the version its header has.</summary>
    /// <remarks><see cref="GetForWritingAsync"/> calls it once it has validated the header, in the
    /// caller's transaction. A raw stream can read its events through an
    /// <see cref="IEventHistoryReader{TEvent, TStreamRecord}"/> and fold them.</remarks>
    /// <param name="stream">The untracked header of the stream to load.</param>
    /// <param name="cancellationToken">Cancels the load.</param>
    /// <returns>The aggregate, at the header's version and without pending events.</returns>
    protected abstract Task<TAggregate> LoadAggregateAsync(
        TStreamRecord stream,
        CancellationToken cancellationToken
    );

    // Reads the filtered header without tracking it. An inline state store reads its state row in
    // the same statement.
    private protected virtual Task<TStreamRecord?> FindStreamAsync(
        Guid id,
        CancellationToken cancellationToken
    ) =>
        CallerCancellation.AwaitAndTranslateAsync(
            _database
                .Set<TStreamRecord>()
                .AsNoTracking()
                .SingleOrDefaultAsync(row => row.Id == id, cancellationToken),
            cancellationToken
        );

    // Encodes what an inline state store writes beside the events, without tracking anything, and
    // returns the step that tracks it.
    private protected virtual Action? EncodeInlineState(
        TStreamRecord stream,
        TAggregate aggregate,
        long version,
        DateTimeOffset recordedAt
    ) => null;

    /// <summary>Loads an aggregate at its current stream version, in the caller's
    /// transaction.</summary>
    /// <param name="id">The stream's ID.</param>
    /// <param name="expectedVersion">The version that the caller last saw, to refuse a stale
    /// command; 0 to refuse a stream that already exists; null to accept the current one.</param>
    /// <param name="cancellationToken">Cancels the load.</param>
    /// <returns>The aggregate, or null when the stream does not exist.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The ID is empty or the expected version is
    /// negative.</exception>
    /// <exception cref="StreamVersionMismatchException">The stream exists at a version other than
    /// <paramref name="expectedVersion"/>.</exception>
    /// <exception cref="InvalidOperationException">The context has no open transaction, its
    /// transaction ended or was replaced during the load, it already tracks the stream, or
    /// <see cref="CreateStream"/> returned null or a tracked or started header.</exception>
    /// <exception cref="InvalidDataException">The stream header is not valid, the load returned
    /// null or an aggregate that does not match the header or whose pending events are null or not
    /// empty, or an inline state row is missing or differs from the header.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the load, or the
    /// load failed after the cancellation: in EF or the driver, or because
    /// <see cref="LoadAggregateAsync"/> ended with a cancellation of another token or an exception
    /// that has a <see cref="System.Data.Common.DbException"/> in its chain. That exception is the
    /// inner one. Any other failure of <see cref="LoadAggregateAsync"/> is thrown as it is.
    /// SQLite doesn't interrupt a wait for a lock: there the call ends only when the lock is
    /// released or the command timeout passes.</exception>
    public async Task<TAggregate?> GetForWritingAsync(
        Guid id,
        long? expectedVersion = null,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfEqual(id, Guid.Empty);
        if (expectedVersion is < 0)
            throw new ArgumentOutOfRangeException(nameof(expectedVersion));

        var transaction = RequireTransaction();
        if (_database.Set<TStreamRecord>().Local.Any(row => row.Id == id))
            throw new InvalidOperationException(
                "Use one terminal append per stream in a fresh context."
            );

        _loadedStreams.Remove(id);
        var stream = await FindStreamAsync(id, cancellationToken);
        if (stream is null)
        {
            stream = CreateStream(id)
                ?? throw new InvalidOperationException("CreateStream returned null.");
            stream.Id = id;
            stream.StreamType = _streamType;
            if (stream.Version != 0 || _database.Entry(stream).State != EntityState.Detached)
                throw new InvalidOperationException("Return a detached unstarted stream.");
            if (!ReferenceEquals(transaction, CallerTransaction.FindOpen(_database)))
                throw new InvalidOperationException(
                    "The context's transaction changed during loading."
                );

            _loadedStreams[id] = new(stream, null, transaction, expectedVersion);
            return null;
        }

        EventStreamValidation.ValidateExistingStream(stream, _streamType);
        if (expectedVersion is { } expectation && expectation != stream.Version)
            throw new StreamVersionMismatchException(id, expectation, stream.Version);

        var aggregate = await DatabaseCancellation.AwaitAndTranslateAsync(
            LoadAsync(),
            cancellationToken
        ) ?? throw new InvalidDataException("LoadAggregateAsync returned null.");
        if (
            aggregate.Id != id
            || aggregate.ExpectedVersion != stream.Version
            || aggregate.Version != stream.Version
            || aggregate.PendingEvents is not { Count: 0 }
        )
            throw new InvalidDataException(
                "Reconstituted aggregate does not represent the captured stream version."
            );
        if (!ReferenceEquals(transaction, CallerTransaction.FindOpen(_database)))
            throw new InvalidOperationException(
                "The context's transaction changed during loading."
            );

        _loadedStreams[id] = new(stream, aggregate, transaction, expectedVersion);
        return aggregate;

        async Task<TAggregate?> LoadAsync() => await LoadAggregateAsync(stream, cancellationToken);
    }

    /// <summary>Adds an aggregate's pending events, and in an inline state store its state, to the
    /// context.</summary>
    /// <remarks>It runs no SQL. The caller's own save does, and reports a cancellation as EF does:
    /// on SQL Server also as a <see cref="DbUpdateException"/>. It encodes and checks every event
    /// and the state before it tracks anything.</remarks>
    /// <param name="aggregate">The aggregate that this store loaded, or a new one for a stream it
    /// found missing.</param>
    /// <param name="cancellationToken">Cancels the append.</param>
    /// <returns>The stream version and recorded time of the added events.</returns>
    /// <exception cref="ArgumentException">The aggregate's pending events are null or hold a
    /// null.</exception>
    /// <exception cref="StreamVersionMismatchException">The stream was loaded as missing but the
    /// aggregate or the load expected an existing version.</exception>
    /// <exception cref="System.Text.Json.JsonException">The JSON admission of <c>Gloaming.Json</c>
    /// refuses an encoded payload, or it is longer than the events table's
    /// <see cref="EventSourcingStorageOptions.MaxPayloadBytes"/>.</exception>
    /// <exception cref="InvalidOperationException">This store didn't load the stream in the
    /// context's open transaction or already appended to it, the aggregate isn't the loaded one,
    /// changed its expected version, has no pending events or has a version that doesn't count
    /// them, or the context already tracks the header or the state row. It is also thrown when
    /// <see cref="CreateStream"/> returned a header without its complete primary key; when the
    /// event mapping returned null, a row that is used twice or already tracked, or a row with a
    /// blank or too long event name, a schema version below 1, no JSON payload or another stream
    /// key; when the state mapping returned null, a row that is already tracked or a row with a
    /// filled navigation; and when the recorded time, the later of the store's
    /// <see cref="TimeProvider"/> and the stream's last append, is before 1970-01-01
    /// UTC.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the events were
    /// added.</exception>
    public Task<EventAppendResult> AppendAsync(
        TAggregate aggregate,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(aggregate);
        cancellationToken.ThrowIfCancellationRequested();
        if (
            !_loadedStreams.TryGetValue(aggregate.Id, out var loaded)
            || loaded.HasAppended
            || !ReferenceEquals(loaded.Transaction, RequireTransaction())
            || (loaded.Aggregate is not null && !ReferenceEquals(loaded.Aggregate, aggregate))
        )
            throw new InvalidOperationException(
                "Append the aggregate from this store's active observation once."
            );
        if (
            loaded.Aggregate is null
            && (aggregate.ExpectedVersion != 0 || loaded.Expectation is > 0)
        )
            throw new StreamVersionMismatchException(
                aggregate.Id,
                loaded.Expectation is > 0 ? loaded.Expectation.Value : aggregate.ExpectedVersion,
                null
            );
        if (
            loaded.Aggregate is not null
            && aggregate.ExpectedVersion != loaded.ObservedStream.Version
        )
            throw new InvalidOperationException(
                "The aggregate must keep the expected version it was loaded with."
            );
        if (aggregate.PendingEvents is null)
            throw new ArgumentException(
                "The aggregate's PendingEvents is null.",
                nameof(aggregate)
            );
        if (aggregate.PendingEvents.Count == 0)
            throw new InvalidOperationException(
                "Append requires accepted events; an empty decision needs no append."
            );

        var append = _encoder.Encode(loaded.ObservedStream, aggregate, cancellationToken);
        var trackInlineState = EncodeInlineState(
            loaded.ObservedStream,
            aggregate,
            append.NextVersion,
            append.RecordedAt
        );
        cancellationToken.ThrowIfCancellationRequested();

        // Every event and the state are encoded, so a refusal can no longer leave part of them
        // tracked.
        if (loaded.ObservedStream.Version == 0)
        {
            loaded.ObservedStream.CreatedAt = append.RecordedAt;
            _database.Set<TStreamRecord>().Add(loaded.ObservedStream);
        }
        else
            _database.Set<TStreamRecord>().Attach(loaded.ObservedStream);
        loaded.ObservedStream.Version = append.NextVersion;
        loaded.ObservedStream.UpdatedAt = append.RecordedAt;
        loaded.ObservedStream.ConcurrencyStamp = Guid.NewGuid();
        // Detect only the header this append changed; the consumer's own edits stay as they are.
        _database.Entry(loaded.ObservedStream).DetectChanges();
        _database.Set<TStoredEventRecord>().AddRange(append.Rows);
        trackInlineState?.Invoke();

        // Pending events remain on the aggregate; this observation must not append them twice.
        loaded.HasAppended = true;
        return Task.FromResult(new EventAppendResult(append.NextVersion, append.RecordedAt));
    }

    private IDbContextTransaction RequireTransaction() =>
        CallerTransaction.FindOpen(_database)
        ?? throw new InvalidOperationException(
            "Loading or appending to an event stream requires the caller's open transaction."
        );

    private sealed class StreamWriteObservation(
        TStreamRecord stream,
        TAggregate? aggregate,
        IDbContextTransaction transaction,
        long? expectation
    )
    {
        internal TStreamRecord ObservedStream { get; } = stream;
        internal TAggregate? Aggregate { get; } = aggregate;
        internal IDbContextTransaction Transaction { get; } = transaction;
        internal long? Expectation { get; } = expectation;
        internal bool HasAppended { get; set; }
    }
}
