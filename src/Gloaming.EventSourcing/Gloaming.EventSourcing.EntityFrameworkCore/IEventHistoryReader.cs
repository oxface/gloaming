namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>Reads a stream's decoded events up to a version of an observed stream header.</summary>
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
}
