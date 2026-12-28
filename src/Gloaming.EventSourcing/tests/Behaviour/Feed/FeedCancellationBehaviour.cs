using System.Data.Common;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Gloaming.EventSourcing.FeedProof.FeedConsumer;

namespace Gloaming.EventSourcing.FeedBehaviour;

// A page read, a projection turn and an activation cancelled while their statement waits for
// another session's lock: on the feed itself in the caller's transaction, and through the EF
// runner.
public abstract class FeedCancellationBehaviour(FeedHarness harness)
{
    private static readonly FeedLimits Limits = new(32, 1024 * 1024);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("read", "feed_entries")]
    [InlineData("project", "projection_checkpoints")]
    [InlineData("project", "feed_entries")]
    [InlineData("activate", "projection_checkpoints")]
    [InlineData("run projection", "projection_checkpoints")]
    [InlineData("run projection", "feed_entries")]
    [InlineData("run activation", "projection_checkpoints")]
    public async Task Operation_CancelledWhileItsStatementWaits_ThrowsOperationCanceled(
        string operation,
        string table
    )
    {
        string connection = await harness.CreateAsync();
        await harness.LedgerAsync(connection, 1, 10);
        await using (var services = harness.Services(connection))
            await harness
                .Runner(services)
                .ProjectNextAsync(Ledger(), LedgerProjection, Limits, Token);
        await harness.LedgerAsync(connection, 2, 5);
        await using var waiter = await harness.OpenAsync(connection);
        await using var holder = await harness.Database.HoldTableAsync(
            waiter,
            connection,
            harness.Location.Schema,
            table,
            Token
        );
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            operation.StartsWith("run", StringComparison.Ordinal)
                ? RunOnRunnerAsync(connection, waiter, operation, caller)
                : RunOnFeedAsync(connection, waiter, operation, caller)
        );
        Assert.Equal(caller.Token, cancelled.CancellationToken);
    }

    protected async Task RunOnFeedAsync(
        string connection,
        DbConnection waiter,
        string operation,
        CancellationTokenSource caller
    )
    {
        await using var transaction = await harness.Database.BeginUnlockedAsync(waiter, Token);
        await CancelOnceItWaitsAsync(
            connection,
            waiter,
            () =>
                operation switch
                {
                    "read" => harness.Feed.ReadAsync(
                        waiter,
                        transaction,
                        harness.Start,
                        Limits,
                        caller.Token
                    ),
                    "project" => harness.Feed.ProjectNextAsync(
                        transaction,
                        Ledger(),
                        new NoOutput(),
                        Limits,
                        caller.Token
                    ),
                    _ => harness.Feed.ActivateAsync(
                        transaction,
                        "ledger",
                        "v1",
                        null,
                        caller.Token
                    ),
                },
            caller
        );
    }

    // The runner opens the waiting session itself, because it takes only a context without an open
    // connection.
    protected async Task RunOnRunnerAsync(
        string connection,
        DbConnection waiter,
        string operation,
        CancellationTokenSource caller
    )
    {
        await waiter.CloseAsync();
        await using var services = new ServiceCollection()
            .AddScoped(_ =>
            {
                var context = new Views(
                    harness.Database.Use(new DbContextOptionsBuilder<Views>(), connection).Options
                );
                context.Database.SetDbConnection(waiter);
                return context;
            })
            .BuildServiceProvider();
        var runner = harness.Runner(services);
        await CancelOnceItWaitsAsync(
            connection,
            waiter,
            () =>
                operation == "run projection"
                    ? runner.ProjectNextAsync(Ledger(), LedgerProjection, Limits, caller.Token)
                    : runner.ActivateAsync("ledger", "v1", null, caller.Token),
            caller
        );
    }

    private Task CancelOnceItWaitsAsync(
        string connection,
        DbConnection waiter,
        Func<Task> operation,
        CancellationTokenSource caller
    ) => harness.Database.CancelOnceItWaitsAsync(waiter, connection, operation, caller, Token);

    private sealed class NoOutput : IProjection
    {
        public Task ApplyAsync(
            DbTransaction transaction,
            string generation,
            FeedPage page,
            CancellationToken cancellationToken
        ) => Task.CompletedTask;
    }
}
