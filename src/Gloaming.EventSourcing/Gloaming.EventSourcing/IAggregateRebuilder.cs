namespace Gloaming.EventSourcing;

/// <summary>Rebuilds one aggregate's inline state from its stored events, in the caller's
/// transaction.</summary>
/// <remarks>The caller commits.</remarks>
/// <typeparam name="TAggregate">The aggregate.</typeparam>
public interface IAggregateRebuilder<TAggregate>
    where TAggregate : class
{
    /// <summary>Replays a stream's events and saves the resulting inline state in the caller's
    /// transaction.</summary>
    /// <param name="id">The stream's ID.</param>
    /// <param name="cancellationToken">Cancels the rebuild.</param>
    /// <returns>The version and time of the rebuilt stream, or null when the stream does not
    /// exist.</returns>
    Task<AggregateRebuildResult?> RebuildAsync(
        Guid id,
        CancellationToken cancellationToken = default
    );
}
