using Gloaming.EntityFrameworkCore;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.EntityFrameworkCore.Postgres;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.ContributionsPostgres.IntegrationTests;

// The harness every contribution test class shares; each class keeps its own context and schema.
internal static class ContributionProof
{
    internal static CancellationToken Token => TestContext.Current.CancellationToken;

    // Each call builds new options, and so a new save coordinator.
    internal static DbContextOptions<TContext> Options<TContext>(
        string connection,
        QueryTrackingBehavior tracking = QueryTrackingBehavior.TrackAll,
        params IInterceptor[] interceptors
    )
        where TContext : DbContext =>
        new DbContextOptionsBuilder<TContext>()
            .UseNpgsql(connection)
            .UseQueryTrackingBehavior(tracking)
            .AddInterceptors(interceptors)
            .ConfigureGloamingCapabilities<TContext>(Capabilities<TContext>.Provider)
            .Options;

    // The context's EF schema, and the module's outbox from the storage DDL beside it.
    internal static async Task CreateAsync<TContext>(TContext database, StorageTable outbox)
        where TContext : DbContext
    {
        await using (database)
        {
            await database.Database.EnsureCreatedAsync(Token);
            await database.CreateOutboxAsync(outbox, Token);
        }
    }

    // Runs one operation in its own committed transaction and disposes the context.
    internal static async Task<T> WriteAsync<TContext, T>(
        TContext database,
        Func<TContext, Task<T>> operation
    )
        where TContext : DbContext
    {
        await using (database)
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            T result = await operation(database);
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
            return result;
        }
    }

    // The registered guards resolve no scoped service, so one provider serves every context of
    // a type.
    private static class Capabilities<TContext>
        where TContext : DbContext
    {
        internal static readonly ServiceProvider Provider = new ServiceCollection()
            .AddPostgresContributions<TContext>()
            .BuildServiceProvider();
    }
}
