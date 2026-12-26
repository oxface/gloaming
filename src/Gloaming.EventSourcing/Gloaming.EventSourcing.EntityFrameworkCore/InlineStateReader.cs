using System.Linq.Expressions;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>Native loading and metadata validation for an explicitly mapped inline row.</summary>
public sealed class InlineStateReader<TStreamRecord, TInlineStateRecord>
    where TStreamRecord : class, IEventStreamRecord
    where TInlineStateRecord : class, IInlineStateRecord
{
    private readonly DbContext _database;

    // EF relationship metadata maps this state row's foreign-key properties to the stream record's primary key.
    private readonly IForeignKey _streamForeignKey;

    /// <summary>Binds native expression-based inline-state lookup to the provided context.</summary>
    public InlineStateReader(DbContext database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
        _streamForeignKey = InlineStateMetadata.StreamForeignKey(
            database.Model,
            typeof(TStreamRecord),
            typeof(TInlineStateRecord)
        );
    }

    // The validated relationship, for the writer of the same rows in the same context.
    internal IForeignKey StreamForeignKey => _streamForeignKey;

    /// <summary>Loads the mapped inline state for the captured stream and validates matching identity/version metadata; it does not repair stale state.</summary>
    /// <exception cref="InvalidOperationException">The context's transaction was ended underneath
    /// EF.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the read completed.
    /// The exception of EF or the driver, if there was one, is the inner exception. SQLite doesn't
    /// interrupt a wait for a lock: there the call ends only when the lock is released or the command
    /// timeout passes.</exception>
    public async Task<TInlineStateRecord> ReadAsync(
        TStreamRecord observedStream,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(observedStream);
        if (!EventStreamValidation.IsExistingStream(observedStream))
            throw new InvalidDataException("A valid existing stream record is required.");

        // A read may run without a transaction, but not outside the one the caller believes it is in.
        if (
            _database.Database.CurrentTransaction is not null
            && CallerTransaction.FindOpen(_database) is null
        )
            throw new InvalidOperationException(
                "An inline state read requires the caller's transaction to be open, or none."
            );

        var row = await FindAsync(observedStream, cancellationToken);
        if (row is null)
            throw new InvalidDataException(
                "A required inline state is missing or behind its stream."
            );
        Validate(observedStream, row);
        return row;
    }

    internal async Task<TInlineStateRecord?> FindAsync(
        TStreamRecord observedStream,
        CancellationToken cancellationToken
    )
    {
        var keyValues = _streamForeignKey
            .PrincipalKey.Properties.Select(property =>
                property.PropertyInfo!.GetValue(observedStream)
            )
            .ToArray();

        var row = await CallerCancellation.AwaitAndTranslateAsync(
            _database
                .Set<TInlineStateRecord>()
                .AsNoTracking()
                .SingleOrDefaultAsync(
                    StreamKeyPredicate.Create<TInlineStateRecord>(
                        _streamForeignKey.Properties,
                        keyValues
                    ),
                    cancellationToken
                ),
            cancellationToken
        );
        return row;
    }

    // Reads the filtered header and its inline row in one statement. PostgreSQL, and SQL Server
    // with READ_COMMITTED_SNAPSHOT on, read both rows from one snapshot. Under SQL Server's locking
    // read committed the statement has none: it can read the header before an append commits and
    // the state row after it. So a pair whose versions disagree is read again until two reads
    // observe the same rows; only an observation that repeats is what the database retains.
    internal async Task<(TStreamRecord? Stream, TInlineStateRecord? State)> FindWithStreamAsync(
        Guid id,
        CancellationToken cancellationToken
    )
    {
        var observation = await ObserveAsync(id, cancellationToken);
        while (observation?.Stream is { } stream && observation.State?.Version != stream.Version)
        {
            var again = await ObserveAsync(id, cancellationToken);
            if (Repeats(observation, again))
                break;
            observation = again;
        }

        return (observation?.Stream, observation?.State);
    }

    private Task<StreamWithState?> ObserveAsync(Guid id, CancellationToken cancellationToken) =>
        CallerCancellation.AwaitAndTranslateAsync(
            _database
                .Set<TStreamRecord>()
                .AsNoTracking()
                .Where(stream => stream.Id == id)
                .SelectMany(MatchingState(), (stream, state) =>
                    new StreamWithState { Stream = stream, State = state }
                )
                .SingleOrDefaultAsync(cancellationToken),
            cancellationToken
        );

    // Every append and repair writes a new header stamp, so an equal stamp and state version mean
    // no write to this stream committed between the two reads.
    private static bool Repeats(StreamWithState first, StreamWithState? second) =>
        second is not null
        && first.Stream.Version == second.Stream.Version
        && first.Stream.ConcurrencyStamp == second.Stream.ConcurrencyStamp
        && first.State?.Version == second.State?.Version;

    // stream => states.Where(complete key match).DefaultIfEmpty(), which EF translates to a LEFT
    // JOIN on the key, so the header predicate also selects the one state row through its index.
    private Expression<Func<TStreamRecord, IEnumerable<TInlineStateRecord>>> MatchingState()
    {
        var stream = Expression.Parameter(typeof(TStreamRecord), "stream");
        var state = Expression.Parameter(typeof(TInlineStateRecord), "state");
        Expression match = Expression.Constant(true);
        for (int index = 0; index < _streamForeignKey.Properties.Count; index++)
        {
            var foreign = _streamForeignKey.Properties[index].PropertyInfo!;
            var principal = _streamForeignKey.PrincipalKey.Properties[index].PropertyInfo!;
            Expression principalValue = Expression.Property(stream, principal);
            if (principal.PropertyType != foreign.PropertyType)
                principalValue = Expression.Convert(principalValue, foreign.PropertyType);
            match = Expression.AndAlso(
                match,
                Expression.Equal(Expression.Property(state, foreign), principalValue)
            );
        }

        var states = (
            (IQueryable<TInlineStateRecord>)_database.Set<TInlineStateRecord>()
        ).Expression;
        var filtered = Expression.Call(
            typeof(Queryable),
            nameof(Queryable.Where),
            [typeof(TInlineStateRecord)],
            states,
            Expression.Quote(Expression.Lambda<Func<TInlineStateRecord, bool>>(match, state))
        );
        var optional = Expression.Call(
            typeof(Queryable),
            nameof(Queryable.DefaultIfEmpty),
            [typeof(TInlineStateRecord)],
            filtered
        );
        return Expression.Lambda<Func<TStreamRecord, IEnumerable<TInlineStateRecord>>>(
            optional,
            stream
        );
    }

    // Validates a header and inline row whose observation repeated. Ahead state cannot come from a
    // concurrent append then, so it is corruption rather than a concurrency conflict.
    internal void ValidateSnapshot(TStreamRecord observedStream, TInlineStateRecord? row)
    {
        if (row is null)
            throw new InvalidDataException(
                "A required inline state is missing or behind its stream."
            );
        if (row.Version > observedStream.Version)
            throw new InvalidDataException("Inline state cannot be ahead of its stream.");
        Validate(observedStream, row);
    }

    private sealed class StreamWithState
    {
        public TStreamRecord Stream { get; set; } = null!;
        public TInlineStateRecord? State { get; set; }
    }

    /// <summary>Validates an already fetched native row without another database query.</summary>
    public void Validate(TStreamRecord observedStream, TInlineStateRecord row)
    {
        ArgumentNullException.ThrowIfNull(observedStream);
        ArgumentNullException.ThrowIfNull(row);
        if (
            !EventStreamValidation.IsExistingStream(observedStream)
            || row.Version < observedStream.Version
        )
            throw new InvalidDataException(
                "Inline state is behind an invalid or advanced stream record."
            );
        if (
            !_streamForeignKey
                .Properties.Select(property => property.PropertyInfo!.GetValue(row))
                .SequenceEqual(
                    _streamForeignKey.PrincipalKey.Properties.Select(property =>
                        property.PropertyInfo!.GetValue(observedStream)
                    )
                )
        )
            throw new InvalidDataException("Inline state must match the complete stream key.");
        if (row.Version > observedStream.Version)
            throw new StreamVersionMismatchException(
                observedStream.Id,
                observedStream.Version,
                row.Version
            );
        if (!row.RecordedAt.EqualsExact(observedStream.UpdatedAt))
            throw new InvalidDataException("Inline state and stream timestamps disagree.");
    }
}
