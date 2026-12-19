using Gloaming.EventSourcing.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.EventSourcing.Postgres.Tests;

// Builds generations whose test-local projection keeps each case's reducer inline.
internal static class ProjectionFixture
{
    public static ProjectionGeneration<TContext> Create<TContext>(
        string name,
        string generation,
        string definitionId,
        Func<TContext, string, FeedPage, CancellationToken, Task> apply
    )
        where TContext : DbContext =>
        new(name, generation, definitionId, new Inline<TContext>(apply));

    private sealed class Inline<TContext>(
        Func<TContext, string, FeedPage, CancellationToken, Task> apply
    ) : IProjection<TContext>
        where TContext : DbContext
    {
        public Task ApplyAsync(
            TContext database,
            string generation,
            FeedPage page,
            CancellationToken cancellationToken
        ) => apply(database, generation, page, cancellationToken);
    }
}
