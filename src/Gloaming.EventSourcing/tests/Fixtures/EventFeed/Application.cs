using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.EventSourcing.FeedProof;

// Runs one ledger turn against the PostgreSQL feed and holds it before or after the turn's save,
// so a parent test can kill the process inside the turn it owns.
public static class Application
{
    public static async Task Main(string[] args)
    {
        string connection = Environment.GetEnvironmentVariable("FEED_CONNECTION")
            ?? throw new InvalidOperationException("Select a disposable proof database.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        string phase = args[0];
        await using var services = new ServiceCollection()
            .AddDbContext<FeedConsumer.Views>(options =>
                options.UseNpgsql(connection).AddInterceptors(new SaveBarrier(phase))
            )
            .BuildServiceProvider();
        var runner = new ProjectionRunner<FeedConsumer.Views>(
            services.GetRequiredService<IServiceScopeFactory>(),
            new PostgresEventFeed(FeedConsumer.PostgresLocation)
        );
        var result = await runner.ProjectNextAsync(
            FeedConsumer.Ledger(),
            FeedConsumer.LedgerProjection,
            new(32, 1024 * 1024),
            deadline.Token
        );
        if (result.Status != ProjectionTurnStatus.Applied)
            throw new InvalidOperationException(
                "The independent projection did not apply.",
                result.Error
            );
    }

    private static async Task HoldAsync(string requested, string phase, CancellationToken token)
    {
        if (requested != phase)
            return;

        Console.WriteLine(phase.ToUpperInvariant());
        await Task.Delay(Timeout.InfiniteTimeSpan, token);
    }

    private sealed class SaveBarrier(string phase) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            await HoldAsync(phase, "staged", cancellationToken);
            return result;
        }

        public override async ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData,
            int result,
            CancellationToken cancellationToken = default
        )
        {
            await HoldAsync(phase, "saved", cancellationToken);
            return result;
        }
    }
}
