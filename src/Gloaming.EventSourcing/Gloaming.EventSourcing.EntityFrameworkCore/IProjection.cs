using Microsoft.EntityFrameworkCore;

namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>Writes one feed page's output for a projection generation through an EF
/// context.</summary>
/// <remarks>It is the consumer's reducer. <see cref="ProjectionRunner{TContext}.ProjectNextAsync"/>
/// calls it inside the turn's transaction and states what it may write. It can run again for the same
/// events after a rollback, also within one call when the context's execution strategy retries, so it
/// keeps nothing between runs. A pooled context can be the same instance again, after EF has reset
/// it.</remarks>
/// <typeparam name="TContext">The context that the turn resolves for the projection's
/// output.</typeparam>
public interface IProjection<TContext>
    where TContext : DbContext
{
    /// <summary>Writes the output of one page's events, qualified by <paramref name="generation"/>.</summary>
    /// <param name="database">The turn's context, inside its transaction.</param>
    /// <param name="generation">The output generation being written, <see cref="ProjectionGeneration.Generation"/>.</param>
    /// <param name="page">The page of events read in the turn's transaction.</param>
    /// <param name="cancellationToken">Cancels the turn before it commits.</param>
    /// <returns>A task that completes when the output is staged or written.</returns>
    Task ApplyAsync(
        TContext database,
        string generation,
        FeedPage page,
        CancellationToken cancellationToken
    );
}
