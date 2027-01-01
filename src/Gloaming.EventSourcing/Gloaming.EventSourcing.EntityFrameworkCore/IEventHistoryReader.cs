namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>Reads a stream's decoded events, all or a part of them, up to a version of an
/// observed stream header.</summary>
/// <typeparam name="TEvent">The type that the events share.</typeparam>
/// <typeparam name="TStreamRecord">The mapped stream header.</typeparam>
public interface IEventHistoryReader<TEvent, TStreamRecord>
    where TEvent : class
    where TStreamRecord : class, IEventStreamRecord
{
    /// <summary>Reads and checks a stream's events from version 1, without tracking or saving
    /// anything.</summary>
    /// <param name="observedStream">The stream's header, as read earlier.</param>
    /// <param name="throughVersion">The last version to read, or null for the header's
    /// version.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The decoded events in version order.</returns>
    Task<IReadOnlyList<ReplayedEvent<TEvent>>> ReadAsync(
        TStreamRecord observedStream,
        long? throughVersion = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>Reads and checks the last events of a stream before a version, oldest
    /// first.</summary>
    /// <remarks>The stream has earlier events when the first returned version is above 1. The
    /// default body calls <see cref="ReadAsync"/> through the last version of the part and returns
    /// the part, so it costs as much as that read. Implement it for long streams.</remarks>
    /// <param name="observedStream">The stream's header, as read earlier.</param>
    /// <param name="beforeVersion">Only events with a lower version are returned, from 1 to the
    /// header's version + 1; null starts with the event at the header's version.</param>
    /// <param name="maxCount">The most events to return, from 1 to 1000.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The decoded events in version order; empty when <paramref name="beforeVersion"/> is
    /// 1.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="beforeVersion"/> or
    /// <paramref name="maxCount"/> is out of its range.</exception>
    /// <exception cref="InvalidDataException">The header's version or times are not
    /// valid.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the read
    /// completed.</exception>
    async Task<IReadOnlyList<ReplayedEvent<TEvent>>> ReadBeforeAsync(
        TStreamRecord observedStream,
        long? beforeVersion = null,
        int maxCount = HistoryPart.DefaultPartSize,
        CancellationToken cancellationToken = default
    )
    {
        RequireHeader(observedStream, cancellationToken);

        return await ReadPartAsync(
            observedStream,
            HistoryPart.Before(observedStream, beforeVersion, maxCount),
            cancellationToken
        );
    }

    /// <summary>Reads and checks the first events of a stream after a version, oldest
    /// first.</summary>
    /// <remarks>The observed header has later events when the last returned version is below its
    /// version. The default body calls <see cref="ReadAsync"/> through the last version of the part
    /// and returns the part, so it costs as much as that read. Implement it for long
    /// streams.</remarks>
    /// <param name="observedStream">The stream's header, as read earlier.</param>
    /// <param name="afterVersion">Only events with a higher version are returned, from 0 to the
    /// header's version; 0 starts with the first event.</param>
    /// <param name="maxCount">The most events to return, from 1 to 1000.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The decoded events in version order; empty when <paramref name="afterVersion"/> is
    /// the header's version.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="afterVersion"/> or
    /// <paramref name="maxCount"/> is out of its range.</exception>
    /// <exception cref="InvalidDataException">The header's version or times are not
    /// valid.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the read
    /// completed.</exception>
    async Task<IReadOnlyList<ReplayedEvent<TEvent>>> ReadAfterAsync(
        TStreamRecord observedStream,
        long afterVersion,
        int maxCount = HistoryPart.DefaultPartSize,
        CancellationToken cancellationToken = default
    )
    {
        RequireHeader(observedStream, cancellationToken);

        return await ReadPartAsync(
            observedStream,
            HistoryPart.After(observedStream, afterVersion, maxCount),
            cancellationToken
        );
    }

    private static void RequireHeader(
        TStreamRecord observedStream,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(observedStream);
        cancellationToken.ThrowIfCancellationRequested();
        // The stream type is the implementation's to check.
        if (!EventStreamValidation.IsExistingStream(observedStream))
            throw new InvalidDataException("The observed stream version/timestamps are invalid.");
    }

    private async Task<IReadOnlyList<ReplayedEvent<TEvent>>> ReadPartAsync(
        TStreamRecord observedStream,
        HistoryPart part,
        CancellationToken cancellationToken
    )
    {
        if (part.IsEmpty)
            return [];

        var events = await ReadAsync(observedStream, part.ThroughVersion, cancellationToken);
        return events.Where(item => item.StreamVersion > part.AfterVersion).ToArray();
    }
}
