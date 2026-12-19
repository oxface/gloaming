namespace Gloaming.EventSourcing;

/// <summary>A configured aggregate write store. The caller owns the transaction and commit.</summary>
public interface IEventStore<TAggregate>
    where TAggregate : class
{
    /// <summary>Loads an aggregate and its consistent observed stream version in the owning write transaction; optional expected version rejects stale callers.</summary>
    /// <exception cref="StreamVersionMismatchException">
    /// The stream exists at a version other than <paramref name="expectedVersion"/>.
    /// </exception>
    Task<TAggregate?> GetForWritingAsync(
        Guid id,
        long? expectedVersion = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>Proposes the aggregate accepted pending batch, stream metadata and required inline state against its observed version; does not save or commit.</summary>
    /// <exception cref="StreamVersionMismatchException">
    /// The stream was loaded as missing but the aggregate or the load expected an existing
    /// version; <see cref="StreamVersionMismatchException.Actual"/> is null.
    /// </exception>
    Task<EventAppendResult> AppendAsync(
        TAggregate aggregate,
        CancellationToken cancellationToken = default
    );
}

/// <summary>Version and recorded time of a batch added to the caller's unit of work. Commit remains caller-owned.</summary>
/// <param name="Version">The proposed stream version, which is the position of the batch's last event.</param>
/// <param name="RecordedAt">UTC application append time stamped on every event in the batch, distinct from commit time.</param>
public sealed record EventAppendResult(long Version, DateTimeOffset RecordedAt);
