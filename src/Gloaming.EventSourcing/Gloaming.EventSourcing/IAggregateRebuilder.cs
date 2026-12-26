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
