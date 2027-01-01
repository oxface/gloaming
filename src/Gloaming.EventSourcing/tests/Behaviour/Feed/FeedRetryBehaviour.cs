using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using static Gloaming.EventSourcing.FeedProof.FeedConsumer;

namespace Gloaming.EventSourcing.FeedBehaviour;

// Projection turns and activations over a context whose execution strategy retries. Where a case is
// wrapped, the application calls the runner inside a strategy of its own, taken from another context.
public abstract class FeedRetryBehaviour(FeedHarness harness)
{
    private const int First = 10;
    private const int Second = 5;

    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly FeedLimits Limits = new(32, 1024 * 1024);

    // The generation has a row already, so an event that was applied twice would show in its amount.
    [Theory]
    [InlineData(FaultPoint.Begun, false)]
    [InlineData(FaultPoint.Begun, true)]
    [InlineData(FaultPoint.Read, false)]
    [InlineData(FaultPoint.Read, true)]
    [InlineData(FaultPoint.Saving, false)]
    [InlineData(FaultPoint.Saving, true)]
    [InlineData(FaultPoint.Saved, false)]
    [InlineData(FaultPoint.Saved, true)]
    public async Task TransientFailure_BeforeATurnsCommit_RunsTheReducerAgainFromCleanStateAndAppliesOnce(
        FaultPoint point,
        bool wrapped
    )
    {
        string connection = await SeedAsync();
        var faults = Faults(point);
        await using var services = Retrying(connection, faults);
        var reducer = new ObservedReducer();

        var turn = await ProjectAsync(services, reducer, wrapped, Token);

        Assert.Equal(ProjectionTurnStatus.Applied, turn.Status);
        Assert.Null(turn.CleanupFailure);
        Assert.Single(faults.Thrown);
        Assert.Equal(2, faults.Begun.Distinct().Count());
        Assert.Equal(1, faults.Commits);
        // The turn that could not begin reached no reducer.
        Assert.Equal(
            faults.Begun.Skip(point == FaultPoint.Begun ? 1 : 0),
            reducer.Runs.Select(run => run.Context)
        );
        Assert.All(reducer.Runs, run => Assert.Equal((0, 1), (run.Tracked, run.Events)));
        Assert.Equal(First + Second, await AmountAsync(connection));
        Assert.Equal(
            ProjectionTurnStatus.NoWork,
            (await ProjectAsync(services, reducer, wrapped, Token)).Status
        );
    }

    // The database applied the commit or it did not, and the caller can't tell which. The next turn
    // goes on from the stored checkpoint, so it applies the event only in the second case.
    [Theory]
    [InlineData(FaultPoint.NotCommitted, false)]
    [InlineData(FaultPoint.NotCommitted, true)]
    [InlineData(FaultPoint.Committed, false)]
    [InlineData(FaultPoint.Committed, true)]
    public async Task TransientFailure_DuringATurnsCommit_IsThrownAsUnconfirmedAndTheNextTurnGoesOn(
        FaultPoint point,
        bool wrapped
    )
    {
        bool stored = point == FaultPoint.Committed;
        string connection = await SeedAsync();
        var faults = Faults(point);
        await using var services = Retrying(connection, faults);
        var reducer = new ObservedReducer();

        var uncertain = await Assert.ThrowsAsync<CommitNotConfirmedException>(() =>
            ProjectAsync(services, reducer, wrapped, Token)
        );

        Assert.Equal(
            (Ledger().Name, Ledger().Generation),
            (uncertain.ProjectionName, uncertain.Generation)
        );
        Assert.Same(Assert.Single(faults.Thrown), uncertain.InnerException);
        Assert.Single(reducer.Runs);
        Assert.Equal(1, faults.Commits);
        Assert.Equal(stored ? First + Second : First, await AmountAsync(connection));

        var next = await ProjectAsync(services, reducer, wrapped, Token);

        Assert.Equal(
            stored ? ProjectionTurnStatus.NoWork : ProjectionTurnStatus.Applied,
            next.Status
        );
        Assert.Equal(First + Second, await AmountAsync(connection));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransientCleanupFailure_AfterATurnsCommit_IsReturnedWithoutARepeat(
        bool wrapped
    )
    {
        string connection = await SeedAsync();
        var faults = Faults(FaultPoint.Begun, count: 0);
        await using var services = Retrying(connection, faults);
        var failure = harness.Database.TransientFailure();
        var reducer = new ObservedReducer();
        var runner = new ProjectionRunner<Views>(
            new FailingScopes(
                services.GetRequiredService<IServiceScopeFactory>(),
                faults.Begun,
                failure
            ),
            harness.Feed
        );

        var turn = await RunAsync(
            services,
            token => runner.ProjectNextAsync(Ledger(), reducer, Limits, token),
            wrapped,
            Token
        );

        Assert.Equal(ProjectionTurnStatus.Applied, turn.Status);
        Assert.Same(failure, turn.CleanupFailure);
        Assert.Single(reducer.Runs);
        Assert.Equal(1, faults.Commits);
        Assert.Equal(First + Second, await AmountAsync(connection));
    }

    // One retry gives two attempts. Strategies that multiplied each other would give four.
    // The caller gets the last failure as it occurred; only the application's own strategy puts it into
    // EF's exception.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransientFailure_ThatPersistsInATurn_EndsAfterTheRetriesOfOneStrategy(
        bool wrapped
    )
    {
        string connection = await SeedAsync();
        var faults = Faults(FaultPoint.Saving, count: int.MaxValue);
        await using var services = Retrying(connection, faults);
        var reducer = new ObservedReducer();

        var thrown = await Record.ExceptionAsync(() =>
            ProjectAsync(services, reducer, wrapped, Token)
        );

        Assert.Same(
            faults.Thrown[^1],
            wrapped ? Assert.IsType<RetryLimitExceededException>(thrown).InnerException : thrown
        );
        Assert.Equal(2, reducer.Runs.Count);
        Assert.Equal(First, await AmountAsync(connection));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancellation_BetweenTwoAttemptsOfATurn_IsThrownWithNothingStored(bool wrapped)
    {
        string connection = await SeedAsync();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var faults = Faults(FaultPoint.Saved);
        // EF reports this once an attempt has failed and before it waits for the next one.
        await using var services = Retrying(connection, faults, options =>
            options.LogTo(
                (reported, _) => reported == CoreEventId.ExecutionStrategyRetrying,
                _ => caller.Cancel()
            )
        );
        var reducer = new ObservedReducer();

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ProjectAsync(services, reducer, wrapped, caller.Token)
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.Single(reducer.Runs);
        Assert.Equal(0, faults.Commits);
        Assert.Equal(First, await AmountAsync(connection));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransientFailure_BeforeAnActivationsCommit_IsRepeatedAndActivatesOnce(
        bool wrapped
    )
    {
        string connection = await SeedAsync();
        var faults = Faults(FaultPoint.Begun);
        await using var services = Retrying(connection, faults);
        await ProjectPlainlyAsync(connection);

        var activation = await ActivateAsync(services, wrapped);

        Assert.Equal(ActivationStatus.Activated, activation.Status);
        Assert.Equal(2, faults.Begun.Distinct().Count());
        Assert.Equal(1, faults.Commits);
        Assert.Equal(
            ActivationStatus.AlreadyActive,
            (await ActivateAsync(services, wrapped)).Status
        );
    }

    [Theory]
    [InlineData(FaultPoint.NotCommitted, false)]
    [InlineData(FaultPoint.NotCommitted, true)]
    [InlineData(FaultPoint.Committed, false)]
    [InlineData(FaultPoint.Committed, true)]
    public async Task TransientFailure_DuringAnActivationsCommit_IsThrownAsUnconfirmedWithoutARepeat(
        FaultPoint point,
        bool wrapped
    )
    {
        string connection = await SeedAsync();
        var faults = Faults(point);
        await using var services = Retrying(connection, faults);
        await ProjectPlainlyAsync(connection);

        var uncertain = await Assert.ThrowsAsync<CommitNotConfirmedException>(() =>
            ActivateAsync(services, wrapped)
        );

        Assert.Same(Assert.Single(faults.Thrown), uncertain.InnerException);
        Assert.Single(faults.Begun);
        Assert.Equal(
            point == FaultPoint.Committed
                ? ActivationStatus.AlreadyActive
                : ActivationStatus.Activated,
            (await ActivateAsync(services, wrapped)).Status
        );
    }

    private TransactionFaults Faults(FaultPoint point, int count = 1) =>
        new(point, harness.Database.TransientFailure, count);

    private ServiceProvider Retrying(
        string connection,
        TransactionFaults faults,
        Action<DbContextOptionsBuilder>? configure = null
    ) => harness.RetryingServices(connection, maxRetryCount: 1, options =>
        {
            options.AddInterceptors(faults);
            configure?.Invoke(options);
        });

    // One event is projected already and another one waits.
    private async Task<string> SeedAsync()
    {
        string connection = await harness.CreateAsync();
        await harness.LedgerAsync(connection, 1, First);
        await ProjectPlainlyAsync(connection);
        await harness.LedgerAsync(connection, 2, Second);
        return connection;
    }

    private async Task ProjectPlainlyAsync(string connection)
    {
        await using var services = harness.Services(connection);
        var turn = await harness
            .Runner(services)
            .ProjectNextAsync(Ledger(), LedgerProjection, Limits, Token);
        Assert.Equal(ProjectionTurnStatus.Applied, turn.Status);
    }

    private async Task<int> AmountAsync(string connection)
    {
        await using var services = harness.Services(connection);
        await using var scope = services.CreateAsyncScope();
        var view = scope.ServiceProvider.GetRequiredService<Views>().Set<LedgerView>();
        return (await view.SingleAsync(Token)).Amount;
    }

    private Task<ProjectionTurnResult> ProjectAsync(
        ServiceProvider services,
        IProjection<Views> reducer,
        bool wrapped,
        CancellationToken cancellationToken
    ) =>
        RunAsync(
            services,
            token => harness.Runner(services).ProjectNextAsync(Ledger(), reducer, Limits, token),
            wrapped,
            cancellationToken
        );

    private Task<ActivationResult> ActivateAsync(ServiceProvider services, bool wrapped) =>
        RunAsync(
            services,
            token =>
                harness
                    .Runner(services)
                    .ActivateAsync(Ledger().Name, Ledger().Generation, null, token),
            wrapped,
            Token
        );

    private static async Task<T> RunAsync<T>(
        ServiceProvider services,
        Func<CancellationToken, Task<T>> operation,
        bool wrapped,
        CancellationToken cancellationToken
    )
    {
        if (!wrapped)
            return await operation(cancellationToken);

        await using var scope = services.CreateAsyncScope();
        return await scope
            .ServiceProvider.GetRequiredService<Views>()
            .Database.CreateExecutionStrategy()
            .ExecuteAsync(operation, cancellationToken);
    }

    // What a run of the reducer found before it did anything, and then the ordinary ledger reducer.
    private sealed class ObservedReducer : IProjection<Views>
    {
        public List<(DbContext Context, int Tracked, int Events)> Runs { get; } = [];

        public async Task ApplyAsync(
            Views database,
            string generation,
            FeedPage page,
            CancellationToken cancellationToken
        )
        {
            Runs.Add((database, database.ChangeTracker.Entries().Count(), page.Events.Count));
            await LedgerProjection.ApplyAsync(database, generation, page, cancellationToken);
        }
    }

    // Scopes that throw as they are disposed, once a transaction was begun on their context.
    private sealed class FailingScopes(
        IServiceScopeFactory inner,
        IReadOnlyCollection<DbContext> begun,
        Exception failure
    ) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new FailingScope(inner.CreateScope(), begun, failure);
    }

    private sealed class FailingScope(
        IServiceScope scope,
        IReadOnlyCollection<DbContext> begun,
        Exception failure
    ) : IServiceScope
    {
        public IServiceProvider ServiceProvider => scope.ServiceProvider;

        public void Dispose()
        {
            bool fails = begun.Contains(ServiceProvider.GetRequiredService<Views>());
            scope.Dispose();
            if (fails)
                throw failure;
        }
    }
}
