using Microsoft.EntityFrameworkCore;

namespace Gloaming.EventSourcing.EntityFrameworkCore.Postgres;

/// <summary>
/// A consumer-owned reducer that writes one feed page's output for a projection generation.
/// <see cref="PostgresEventFeed{TContext}.ProjectNextAsync"/> calls it inside the turn's
/// transaction and states what it may write; it can run again after a rollback.
/// </summary>
/// <typeparam name="TContext">The context the turn resolves for the projection's output.</typeparam>
public interface IProjection<TContext>
    where TContext : DbContext
{
    /// <summary>Writes the output of one page's events, qualified by <paramref name="generation"/>.</summary>
    /// <param name="database">The turn's context, inside its transaction.</param>
    /// <param name="generation">The output generation being written, <see cref="ProjectionGeneration{TContext}.Generation"/>.</param>
    /// <param name="page">The page of events read in the turn's transaction.</param>
    /// <param name="cancellationToken">Cancels the turn before it commits.</param>
    Task ApplyAsync(
        TContext database,
        string generation,
        FeedPage page,
        CancellationToken cancellationToken
    );
}
