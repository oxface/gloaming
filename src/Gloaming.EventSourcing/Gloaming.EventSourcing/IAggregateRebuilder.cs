namespace Gloaming.EventSourcing;

/// <summary>Reconstructs one inline aggregate from retained history and saves it in the caller's transaction. The caller commits.</summary>
public interface IAggregateRebuilder<TAggregate>
    where TAggregate : class
{
    /// <summary>Replays one captured stream and saves its inline-state repair in the caller's transaction; the caller commits. Returns null when the stream does not exist.</summary>
    Task<AggregateRebuildResult?> RebuildAsync(
        Guid id,
        CancellationToken cancellationToken = default
    );
}

/// <summary>Captured event-head metadata of reconstructed state. Commit remains caller-owned.</summary>
/// <param name="Version">The captured stream version whose replayed state the repair saved.</param>
/// <param name="RecordedAt">UTC application append time of the last captured event.</param>
public sealed record AggregateRebuildResult(long Version, DateTimeOffset RecordedAt);
