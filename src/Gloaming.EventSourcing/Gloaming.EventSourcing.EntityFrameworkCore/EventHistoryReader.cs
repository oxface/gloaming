using System.Linq.Expressions;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Gloaming.Events.History;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>Reads a stream's events by its complete key, checks their versions and times, and has
/// the consumer decode each.</summary>
/// <typeparam name="TEvent">The type that the events share.</typeparam>
/// <typeparam name="TStreamRecord">The mapped stream header.</typeparam>
/// <typeparam name="TStoredEventRecord">The mapped event row.</typeparam>
public abstract class EventHistoryReader<TEvent, TStreamRecord, TStoredEventRecord>
    : IEventHistoryReader<TEvent, TStreamRecord>
    where TEvent : class
    where TStreamRecord : class, IEventStreamRecord
    where TStoredEventRecord : class, IStoredEventRecord
{
    private readonly DbContext _database;
    private readonly string _streamType;
    private readonly IForeignKey _streamForeignKey;

    /// <summary>Binds the context and stream type of a history reader.</summary>
    /// <param name="database">The consumer's context, which maps both row types.</param>
    /// <param name="streamType">The stream type of the streams to read.</param>
    /// <exception cref="ArgumentException">The stream type is blank.</exception>
    /// <exception cref="InvalidOperationException">The model does not map the event row's reference
    /// to the complete stream key with unconverted properties.</exception>
    protected EventHistoryReader(DbContext database, string streamType)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentException.ThrowIfNullOrWhiteSpace(streamType);

        _streamForeignKey = StreamModel.StreamForeignKey(
            database.Model,
            typeof(TStreamRecord),
            typeof(TStoredEventRecord)
        );
        if (
            !_streamForeignKey
                .PrincipalKey.Properties.Concat(_streamForeignKey.Properties)
                .All(StreamModel.IsUnconvertedMember)
        )
            throw new InvalidOperationException("Use mapped unconverted stream/event keys.");

        _database = database;
        _streamType = streamType;
    }

    /// <summary>Returns the event that a stored row holds.</summary>
    /// <remarks>When it returns null, <see cref="ReadAsync"/> throws
    /// <see cref="InvalidDataException"/>.</remarks>
    /// <param name="record">The stored row.</param>
    /// <returns>The event, never null.</returns>
    protected abstract TEvent DecodeEvent(TStoredEventRecord record);

    /// <summary>Reads and decodes a stream's events from version 1 through a version of an observed
    /// stream header.</summary>
    /// <remarks>A read needs no transaction. An exception from <see cref="DecodeEvent"/> passes
    /// unchanged: a decoder that uses the <c>JsonEventCodec</c> of
    /// <c>Gloaming.Events.Serialization</c> throws <c>EventDecodingException</c> for an event that
    /// it cannot decode.</remarks>
    /// <param name="observedStream">The stream's header, as read earlier.</param>
    /// <param name="throughVersion">The last version to read, or null for the header's
    /// version.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The decoded events in version order.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The last version is less than 1 or past the
    /// header's version.</exception>
    /// <exception cref="InvalidDataException">The header is not valid, the event times disagree
    /// with it, or <see cref="DecodeEvent"/> returned null.</exception>
    /// <exception cref="EventHistoryException">The events have a gap, a missing version or recorded
    /// times that go back.</exception>
    /// <exception cref="InvalidOperationException">The context's transaction was ended underneath
    /// EF.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the read
    /// completed. The exception of EF or the driver, if there was one, is the inner exception.
    /// SQLite doesn't interrupt a wait for a lock: there the call ends only when the lock is
    /// released or the command timeout passes.</exception>
    public async Task<IReadOnlyList<ReplayedEvent<TEvent>>> ReadAsync(
        TStreamRecord observedStream,
        long? throughVersion = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(observedStream);
        cancellationToken.ThrowIfCancellationRequested();
        EventStreamValidation.ValidateExistingStream(observedStream, _streamType);

        // Fixed before the query, so an append that commits during the read is left out.
        long targetVersion = throughVersion ?? observedStream.Version;
        if (targetVersion < 1 || targetVersion > observedStream.Version)
            throw new ArgumentOutOfRangeException(nameof(throughVersion));

        // A read may run without a transaction, but not outside the one the caller believes it is in.
        if (
            _database.Database.CurrentTransaction is not null
            && CallerTransaction.FindOpen(_database) is null
        )
            throw new InvalidOperationException(
                "An event history read requires the caller's transaction to be open, or none."
            );

        var prefix = CapturedPrefix.Capture(observedStream, targetVersion);
        var rows = await CallerCancellation.AwaitAndTranslateAsync(
            _database
                .Set<TStoredEventRecord>()
                .AsNoTracking()
                .Where(MatchesStream(observedStream))
                .Where(record => record.StreamVersion <= targetVersion)
                .OrderBy(record => record.StreamVersion)
                .ToArrayAsync(cancellationToken),
            cancellationToken
        );

        // Validate metadata before decoding any payload. Never conceal a missing tail.
        prefix.Validate(
            rows.Select(record => new HistoryPosition(record.StreamVersion, record.RecordedAt))
                .ToArray()
        );

        var events = new ReplayedEvent<TEvent>[rows.Length];
        for (int index = 0; index < rows.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var record = rows[index];
            var decodedEvent = DecodeEvent(record)
                ?? throw new InvalidDataException("An event decoder returned null.");
            events[index] = new(record.StreamVersion, record.RecordedAt, decodedEvent);
        }

        return events;
    }

    private Expression<Func<TStoredEventRecord, bool>> MatchesStream(TStreamRecord observedStream)
    {
        var keyValues = _streamForeignKey
            .PrincipalKey.Properties.Select(property =>
                property.PropertyInfo!.GetValue(observedStream)
            )
            .ToArray();
        if (keyValues.Any(value => value is null))
            throw new ArgumentException("Supply the complete observed stream key.");

        return StreamKeyPredicate.Create<TStoredEventRecord>(
            _streamForeignKey.Properties,
            keyValues
        );
    }
}
