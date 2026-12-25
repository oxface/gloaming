using System.Linq.Expressions;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Gloaming.Events.History;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>Native complete-key prefix loading and integrity checks; consumers decode each event.</summary>
public abstract class EventHistoryReader<TEvent, TStreamRecord, TStoredEventRecord>
    : IEventHistoryReader<TEvent, TStreamRecord>
    where TEvent : class
    where TStreamRecord : class, IEventStreamRecord
    where TStoredEventRecord : class, IStoredEventRecord
{
    private readonly DbContext database;
    private readonly string streamType;
    private readonly IForeignKey streamForeignKey;

    /// <summary>Binds the native context and stable stream discriminator without selecting a serializer or reducer.</summary>
    protected EventHistoryReader(DbContext database, string streamType)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentException.ThrowIfNullOrWhiteSpace(streamType);

        streamForeignKey = StreamModel.StreamForeignKey(
            database.Model,
            typeof(TStreamRecord),
            typeof(TStoredEventRecord)
        );
        if (
            !streamForeignKey
                .PrincipalKey.Properties.Concat(streamForeignKey.Properties)
                .All(StreamModel.IsUnconvertedMember)
        )
            throw new InvalidOperationException("Use mapped unconverted stream/event keys.");

        this.database = database;
        this.streamType = streamType;
    }

    /// <summary>Decodes the concrete payload using consumer-owned aliases, schemas and serialization.</summary>
    protected abstract TEvent DecodeEvent(TStoredEventRecord record);

    /// <summary>Reads positions 1 through the requested version, bounded by the observed stream.</summary>
    /// <exception cref="InvalidOperationException">The context's transaction was ended underneath
    /// EF.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the read completed.
    /// The exception of EF or the driver, if there was one, is the inner exception. SQLite doesn't
    /// interrupt a wait for a lock: there the call ends only when the lock is released or the command
    /// timeout passes.</exception>
    public async Task<IReadOnlyList<ReplayedEvent<TEvent>>> ReadAsync(
        TStreamRecord observedStream,
        long? throughVersion = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(observedStream);
        cancellationToken.ThrowIfCancellationRequested();
        EventStreamValidation.ValidateExistingStream(observedStream, streamType);

        // Capture the bound and endpoints before querying. Do not discover a newer stream version.
        long targetVersion = throughVersion ?? observedStream.Version;
        if (targetVersion < 1 || targetVersion > observedStream.Version)
            throw new ArgumentOutOfRangeException(nameof(throughVersion));

        // A read may run without a transaction, but not outside the one the caller believes it is in.
        if (
            database.Database.CurrentTransaction is not null
            && CallerTransaction.FindOpen(database) is null
        )
            throw new InvalidOperationException(
                "An event history read requires the caller's transaction to be open, or none."
            );

        var prefix = CapturedPrefix.Capture(observedStream, targetVersion);
        var rows = await CallerCancellation.AwaitAndTranslateAsync(
            database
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
        var keyValues = streamForeignKey
            .PrincipalKey.Properties.Select(property =>
                property.PropertyInfo!.GetValue(observedStream)
            )
            .ToArray();
        if (keyValues.Any(value => value is null))
            throw new ArgumentException("Supply the complete observed stream key.");

        return StreamKeyPredicate.Create<TStoredEventRecord>(
            streamForeignKey.Properties,
            keyValues
        );
    }
}
