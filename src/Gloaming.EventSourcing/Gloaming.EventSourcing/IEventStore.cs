namespace Gloaming.EventSourcing;

/// <summary>Loads aggregates for writing and adds their new events to the caller's unit of
/// work.</summary>
/// <remarks>The caller owns the transaction, the save and the commit.</remarks>
/// <typeparam name="TAggregate">The aggregate.</typeparam>
public interface IEventStore<TAggregate>
    where TAggregate : class
{
    /// <summary>Loads an aggregate at its current stream version, in the caller's
    /// transaction.</summary>
    /// <param name="id">The stream's ID.</param>
    /// <param name="expectedVersion">The version that the caller last saw, to refuse a stale
    /// command; 0 to refuse a stream that already exists; null to accept the current one.</param>
    /// <param name="cancellationToken">Cancels the load.</param>
    /// <returns>The aggregate, or null when the stream does not exist.</returns>
    /// <exception cref="StreamVersionMismatchException">The stream exists at a version other than
    /// <paramref name="expectedVersion"/>.</exception>
    Task<TAggregate?> GetForWritingAsync(
        Guid id,
        long? expectedVersion = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>Adds an aggregate's pending events to the caller's unit of work, against the
    /// version it was loaded at.</summary>
    /// <remarks>It saves and commits nothing.</remarks>
    /// <param name="aggregate">The aggregate that the store loaded, or a new one for a stream it
    /// found missing.</param>
    /// <param name="cancellationToken">Cancels the append.</param>
    /// <returns>The stream version and recorded time of the added events.</returns>
    /// <exception cref="StreamVersionMismatchException">The stream was loaded as missing but the
    /// aggregate or the load expected an existing version;
    /// <see cref="StreamVersionMismatchException.ObservedVersion"/> is null.</exception>
    Task<EventAppendResult> AppendAsync(
        TAggregate aggregate,
        CancellationToken cancellationToken = default
    );
}
