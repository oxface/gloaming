using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

// A regeneration over a context whose execution strategy retries. Where a case is wrapped, the
// application calls the regeneration inside a strategy of its own, taken from another context.
public abstract class RegenerationRetryBehaviour(TestDatabase provider)
    : RegenerationProof(provider)
{
    // The amount of the damaged state, and of the state that the two events give.
    private const int Damaged = 99;
    private const int Repaired = 15;

    [Theory]
    [InlineData(FaultPoint.Begun, false)]
    [InlineData(FaultPoint.Begun, true)]
    [InlineData(FaultPoint.Read, false)]
    [InlineData(FaultPoint.Read, true)]
    [InlineData(FaultPoint.Saving, false)]
    [InlineData(FaultPoint.Saving, true)]
    [InlineData(FaultPoint.Saved, false)]
    [InlineData(FaultPoint.Saved, true)]
    public async Task TransientFailure_BeforeTheCommit_IsRepeatedInAFreshScopeAndStoredOnce(
        FaultPoint point,
        bool wrapped
    )
    {
        var (connection, id) = await SeedDamagedAsync();
        var faults = Faults(point);
        await using var container = Retrying(connection, faults);

        var result = await RegenerateAsync(container, id, wrapped, Token);

        Assert.Equal(AggregateRegenerationStatus.Completed, result.Status);
        Assert.Equal(1, result.Attempts);
        Assert.Equal(2, result.CapturedHead!.Version);
        Assert.Null(result.CleanupFailure);
        Assert.Single(faults.Thrown);
        Assert.Equal(2, faults.Begun.Distinct().Count());
        AssertDisposed(faults.Begun);
        Assert.Equal(1, faults.Commits);
        await AssertCommittedAsync(Provider, connection, id, Repaired);
    }

    // The database applied the commit or it did not, and the caller can't tell which. A repeat would
    // find out by writing again, so the attempt is the only one.
    [Theory]
    [InlineData(FaultPoint.NotCommitted, false)]
    [InlineData(FaultPoint.NotCommitted, true)]
    [InlineData(FaultPoint.Committed, false)]
    [InlineData(FaultPoint.Committed, true)]
    public async Task TransientFailure_DuringTheCommit_IsThrownAsUnconfirmedWithoutARepeat(
        FaultPoint point,
        bool wrapped
    )
    {
        var (connection, id) = await SeedDamagedAsync();
        var faults = Faults(point);
        await using var container = Retrying(connection, faults);

        var uncertain = await Assert.ThrowsAsync<CommitNotConfirmedException>(() =>
            RegenerateAsync(container, id, wrapped, Token)
        );

        Assert.Equal(id, uncertain.StreamId);
        Assert.Same(Assert.Single(faults.Thrown), uncertain.InnerException);
        AssertDisposed([Assert.Single(faults.Begun)]);
        Assert.Equal(1, faults.Commits);
        await AssertCommittedAsync(
            Provider,
            connection,
            id,
            point == FaultPoint.Committed ? Repaired : Damaged
        );

        var later = await RegenerateAsync(container, id, wrapped, Token);

        Assert.Equal(AggregateRegenerationStatus.Completed, later.Status);
        await AssertCommittedAsync(Provider, connection, id, Repaired);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransientCleanupFailure_AfterTheCommit_IsReturnedWithoutARepeat(bool wrapped)
    {
        var (connection, id) = await SeedDamagedAsync();
        var faults = Faults(FaultPoint.Begun, count: 0);
        var failure = Provider.TransientFailure();
        await using var container = Retrying(connection, faults, services =>
            FailCleanup(services, failure)
        );

        var result = await RegenerateAsync(container, id, wrapped, Token);

        Assert.Equal(AggregateRegenerationStatus.Completed, result.Status);
        Assert.Same(failure, result.CleanupFailure);
        Assert.Equal(1, faults.Commits);
        await AssertCommittedAsync(Provider, connection, id, Repaired);
    }

    // Nothing was committed, so the cleanup failure is thrown, and it is not repeated either.
    [Fact]
    public async Task TransientCleanupFailure_OfAnUnknownStream_IsThrownWithoutARepeat()
    {
        var (connection, _) = await SeedDamagedAsync();
        var faults = Faults(FaultPoint.Begun, count: 0);
        var failure = Provider.TransientFailure();
        await using var container = Retrying(connection, faults, services =>
            FailCleanup(services, failure)
        );

        var thrown = await Record.ExceptionAsync(() =>
            RegenerateAsync(container, Guid.NewGuid(), wrapped: false, Token)
        );

        Assert.Same(failure, thrown);
        Assert.Single(faults.Begun);
        Assert.Equal(0, faults.Commits);
    }

    // One retry gives two attempts. Strategies that multiplied each other would give four.
    // The caller gets the last failure as it occurred; only the application's own strategy puts it into
    // EF's exception.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransientFailure_ThatPersists_EndsAfterTheRetriesOfOneStrategy(bool wrapped)
    {
        var (connection, id) = await SeedDamagedAsync();
        var faults = Faults(FaultPoint.Saving, count: int.MaxValue);
        await using var container = Retrying(connection, faults);

        var thrown = await Record.ExceptionAsync(() =>
            RegenerateAsync(container, id, wrapped, Token)
        );

        Assert.Same(
            faults.Thrown[^1],
            wrapped ? Assert.IsType<RetryLimitExceededException>(thrown).InnerException : thrown
        );
        Assert.Equal(2, faults.Begun.Count);
        AssertDisposed(faults.Begun);
        await AssertCommittedAsync(Provider, connection, id, Damaged);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancellation_BetweenTwoAttempts_IsThrownWithNothingStored(bool wrapped)
    {
        var (connection, id) = await SeedDamagedAsync();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var faults = Faults(FaultPoint.Saved);
        await using var container = Retrying(
            connection,
            faults,
            // EF reports this once an attempt has failed and before it waits for the next one.
            services =>
                services.ConfigureDbContext<LedgerDatabase>(options =>
                    options.LogTo(
                        (reported, _) => reported == CoreEventId.ExecutionStrategyRetrying,
                        _ => caller.Cancel()
                    )
                )
        );

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RegenerateAsync(container, id, wrapped, caller.Token)
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
        AssertDisposed([Assert.Single(faults.Begun)]);
        Assert.Equal(0, faults.Commits);
        await AssertCommittedAsync(Provider, connection, id, Damaged);
    }

    // A context without retries reports the failure itself. EF's own strategy for SQL Server doesn't
    // retry either, and would wrap it.
    [Fact]
    public async Task TransientFailure_OnAContextWithoutRetries_IsThrownAsItOccurred()
    {
        var (connection, id) = await SeedDamagedAsync();
        var faults = Faults(FaultPoint.Saved);
        await using var container = Services(connection, faults).BuildServiceProvider();

        var thrown = await Record.ExceptionAsync(() =>
            Executor(container).RegenerateAsync(id, new(), Token)
        );

        Assert.Same(Assert.Single(faults.Thrown), thrown);
        AssertDisposed([Assert.Single(faults.Begun)]);
        await AssertCommittedAsync(Provider, connection, id, Damaged);
    }

    private TransactionFaults Faults(FaultPoint point, int count = 1) =>
        new(point, Provider.TransientFailure, count);

    private async Task<(string Connection, Guid Id)> SeedDamagedAsync()
    {
        var seeded = await SeedAsync(Provider);
        await ExecuteAsync(
            Provider,
            seeded.Connection,
            SetStateSql(Provider, $$"""{"Amount":{{Damaged}}}""")
        );
        return seeded;
    }

    private ServiceProvider Retrying(
        string connection,
        TransactionFaults faults,
        Action<IServiceCollection>? register = null
    )
    {
        var services = Services(connection, maxRetryCount: 1, faults);
        register?.Invoke(services);
        return services.BuildServiceProvider();
    }

    // The attempt's scope, which builds the rebuilder, then throws as it is disposed.
    private static void FailCleanup(IServiceCollection services, Exception failure)
    {
        services.AddScoped(_ => new TransientCleanup(failure));
        services.AddScoped<IAggregateRebuilder<Ledger>>(scope =>
        {
            _ = scope.GetRequiredService<TransientCleanup>();
            return new LedgerRebuilder(scope.GetRequiredService<LedgerDatabase>());
        });
    }

    private static async Task<AggregateRegenerationResult> RegenerateAsync(
        ServiceProvider container,
        Guid id,
        bool wrapped,
        CancellationToken cancellationToken
    )
    {
        var regenerator = Executor(container);
        if (!wrapped)
            return await regenerator.RegenerateAsync(id, new(), cancellationToken);

        await using var scope = container.CreateAsyncScope();
        return await scope
            .ServiceProvider.GetRequiredService<LedgerDatabase>()
            .Database.CreateExecutionStrategy()
            .ExecuteAsync(
                token => regenerator.RegenerateAsync(id, new(), token),
                cancellationToken
            );
    }

    private sealed class TransientCleanup(Exception failure) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.FromException(failure);
    }
}
