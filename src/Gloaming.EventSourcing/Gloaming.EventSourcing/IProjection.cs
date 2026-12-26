using System.Data.Common;

namespace Gloaming.EventSourcing;

/// <summary>
/// A consumer-owned reducer that writes one feed page's output for a projection generation, on
/// the turn's transaction. <see cref="EventFeed.ProjectNextAsync"/> calls it and states what it
/// may write; it can run again after a rollback.
/// </summary>
public interface IProjection
{
    /// <summary>Writes the output of one page's events, qualified by <paramref name="generation"/>.</summary>
    /// <param name="transaction">The turn's transaction; write only through it.</param>
    /// <param name="generation">The output generation being written, <see cref="ProjectionGeneration.Generation"/>.</param>
    /// <param name="page">The page of events read in the turn's transaction.</param>
    /// <param name="cancellationToken">Cancels the turn before it returns.</param>
    Task ApplyAsync(
        DbTransaction transaction,
        string generation,
        FeedPage page,
        CancellationToken cancellationToken
    );
}
