using System.Data.Common;
using Gloaming.EventSourcing.FeedBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Gloaming.EventSourcing.FeedProof.FeedConsumer;

namespace Gloaming.EventSourcing.Sqlite.Tests;

// What a caller of the runner can rely on whether or not the context retries.
public sealed class ProjectionRunnerRetryTests(SqliteFixture sqlite)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly FeedLimits Limits = new(32, 1024 * 1024);
    private readonly SqliteFeedHarness _harness = new(sqlite);

    // Neither runs the reducer, so EF refuses nothing on a context that retries. A caller who catches
    // the driver's failure keeps catching it, although the strategy has repeated it.
    [Theory]
    [InlineData("activation", false)]
    [InlineData("activation", true)]
    [InlineData("idle turn", false)]
    [InlineData("idle turn", true)]
    public async Task DatabaseFailure_OfAnActivationOrIdleTurn_IsThrownAsItOccurredWithOrWithoutRetries(
        string operation,
        bool retries
    )
    {
        string connection = await _harness.CreateAsync();
        await _harness.LedgerAsync(connection, 1, 10);
        await using (var plain = _harness.Services(connection))
            await _harness
                .Runner(plain)
                .ProjectNextAsync(Ledger(), LedgerProjection, Limits, Token);

        string table = operation == "activation" ? "projection_active" : "projection_checkpoints";
        await _harness.SqlAsync(
            connection,
            _harness.Database.RejectInsertsSql("main", table, "refused")
        );
        var script = new StrategyScript { Repeats = failure => failure is SqliteException };
        await using var services = new ServiceCollection()
            .AddDbContext<Views>(options => options.UseSqlite(connection, provider =>
                {
                    if (retries)
                        provider.ExecutionStrategy(dependencies => new ScriptedStrategy(
                            dependencies,
                            script
                        ));
                }))
            .BuildServiceProvider();
        var runner = _harness.Runner(services);
        DbException? caught = null;

        try
        {
            if (operation == "activation")
                await runner.ActivateAsync("ledger", "v1", null, Token);
            else
                await runner.ProjectNextAsync(Ledger(), LedgerProjection, Limits, Token);
        }
        catch (DbException failure)
        {
            caught = failure;
        }

        Assert.True(_harness.IsFeedRefusal(Assert.IsType<SqliteException>(caught)));
    }

    // The begin fails while another connection holds the write lock.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BusyDatabase_AtTheBeginOfAnActivation_IsThrownAsItOccurredWithOrWithoutRetries(
        bool retries
    )
    {
        string connection = await _harness.CreateAsync();
        await using var holder = await _harness.OpenAsync(connection);
        await using var held = await holder.BeginTransactionAsync(Token);
        string impatient = _harness.Database.WithWriterWait(connection, seconds: 1);
        await using var services = retries
            ? _harness.RetryingServices(impatient, maxRetryCount: 1, _ => { })
            : _harness.Services(impatient);

        var failure = await Assert.ThrowsAsync<SqliteException>(() =>
            _harness.Runner(services).ActivateAsync("ledger", "v1", null, Token)
        );

        Assert.True(_harness.Database.IsWriterExcluded(failure));
    }

    // A transient registration gives another instance for every resolution.
    [Fact]
    public async Task Context_WithoutRetries_IsResolvedOnceForEachTurn()
    {
        string connection = await _harness.CreateAsync();
        int resolutions = 0;
        var options = new DbContextOptionsBuilder<Views>().UseSqlite(connection).Options;
        await using var services = new ServiceCollection()
            .AddTransient(_ =>
            {
                resolutions++;
                return new Views(options);
            })
            .BuildServiceProvider();

        await _harness.Runner(services).ProjectNextAsync(Ledger(), LedgerProjection, Limits, Token);

        Assert.Equal(1, resolutions);
    }
}
