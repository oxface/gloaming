using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.EventStoreBehaviour;
using Gloaming.EventSourcing.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.Sqlite.Tests;

// The points at which the caller can cancel, and the ways in which a strategy can then end. Where the
// strategy never sees a failure, its ending can't matter and one case is enough. The strategy repeats
// each failure once, a cancellation too.
public sealed class StrategyCancellationTests(SqliteFixture sqlite)
    : ScriptedRegenerationProof(sqlite)
{
    // In the order of the operation.
    public enum Point
    {
        StrategyScope = 1,
        BeforeTheFirstCall,
        FirstAttemptsScope,
        Begun,
        Read,
        Saving,
        Saved,
        FirstFailureJudged,
        Waiting,
        BeforeTheSecondCall,
        SecondAttemptsScope,
        SecondAttemptSaved,
        LastFailureJudged,
        Committing,
        AfterTheOperation,
        AfterTheStrategy,
    }

    // What the strategy makes of the failure that it gives up on.
    public enum Ending
    {
        AsItIs = 1,
        InsideAnother,
        WithoutTheCause,
        InAnAggregate,
        WithAnotherToken,
        AsASuccess,
        AsTheLastFailure,
    }

    private static readonly Ending[] WithoutAnEarlierFailure =
    [
        .. Enum.GetValues<Ending>().Where(ending => ending != Ending.AsTheLastFailure),
    ];

    public static TheoryData<Point, Ending> SeenByTheStrategy =>
        [
            .. WithoutAnEarlierFailure.Select(ending => (Point.StrategyScope, ending)),
            .. new[]
            {
                Point.FirstFailureJudged,
                Point.Waiting,
                Point.LastFailureJudged,
            }.SelectMany(_ => Enum.GetValues<Ending>(), (point, ending) => (point, ending)),
        ];

    public static MatrixTheoryData<Point, Ending> AfterTheEnd =>
        new([Point.AfterTheOperation, Point.AfterTheStrategy], WithoutAnEarlierFailure);

    public static MatrixTheoryData<Point, Ending, bool> AfterTheEndWithCleanup =>
        new(
            [Point.AfterTheOperation, Point.AfterTheStrategy],
            WithoutAnEarlierFailure,
            [false, true]
        );

    // The attempt itself ends with the cancellation, and the strategy is told nothing of it.
    [Theory]
    [InlineData(Point.FirstAttemptsScope)]
    [InlineData(Point.Begun)]
    [InlineData(Point.Read)]
    [InlineData(Point.Saving)]
    [InlineData(Point.Saved)]
    [InlineData(Point.SecondAttemptsScope)]
    [InlineData(Point.SecondAttemptSaved)]
    public async Task Cancellation_InsideAnAttempt_IsThrownAsTheCallersAndNotGivenToTheStrategy(
        Point point
    )
    {
        var (connection, id) = await SeedDamagedAsync();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var run = new Run(point, Ending.InsideAnother, caller);
        await using var container = Scripted(connection, run.Script, run.Faults, run.Waiting);

        var thrown = await Record.ExceptionAsync(() =>
            Executor(container, run.Scope).RegenerateAsync(id, new(), caller.Token)
        );

        var cancelled = Assert.IsAssignableFrom<OperationCanceledException>(thrown);
        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.Null(cancelled.InnerException);
        Assert.Empty(run.GivenUp);
        await AssertNothingStoredAsync(run, connection, id);
    }

    // The caller has cancelled when the strategy calls. No attempt starts, so the failure of the one
    // before is the cause, unless the strategy then fails itself.
    [Theory]
    [InlineData(Point.BeforeTheFirstCall, false)]
    [InlineData(Point.BeforeTheFirstCall, true)]
    [InlineData(Point.BeforeTheSecondCall, false)]
    [InlineData(Point.BeforeTheSecondCall, true)]
    public async Task Cancellation_WhenTheStrategyCalls_StartsNoAttemptAndKeepsTheCause(
        Point point,
        bool strategyFails
    )
    {
        var (connection, id) = await SeedDamagedAsync();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var failure = new IOException("The strategy failed.");
        var run = new Run(point, Ending.AsItIs, caller);
        var script = strategyFails
            ? run.Script with
            {
                AfterExecution = () => throw failure,
            }
            : run.Script;
        await using var container = Scripted(connection, script, run.Faults, run.Waiting);

        var thrown = await Record.ExceptionAsync(() =>
            Executor(container, run.Scope).RegenerateAsync(id, new(), caller.Token)
        );

        Assert.Equal(strategyFails ? 1 : 0, run.GivenUp.Count);
        AssertCallers(
            strategyFails ? failure : run.Faults.Thrown.SingleOrDefault(),
            thrown,
            caller.Token
        );
        await AssertNothingStoredAsync(run, connection, id);
    }

    // The cancellation comes between two attempts or after the last one, and the strategy ends over it.
    [Theory]
    [MemberData(nameof(SeenByTheStrategy))]
    public async Task Cancellation_OutsideAnAttempt_IsThrownAsTheCallersWithWhatTheStrategyThrew(
        Point point,
        Ending ending
    )
    {
        var (connection, id) = await SeedDamagedAsync();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var run = new Run(point, ending, caller);
        await using var container = Scripted(connection, run.Script, run.Faults, run.Waiting);

        var thrown = await Record.ExceptionAsync(() =>
            Executor(container, run.Scope).RegenerateAsync(id, new(), caller.Token)
        );

        // A strategy that hides the failure leaves that of the last attempt as the cause.
        AssertCallers(
            Assert.Single(run.GivenUp) ?? run.Faults.Thrown.LastOrDefault(),
            thrown,
            caller.Token
        );
        await AssertNothingStoredAsync(run, connection, id);
    }

    [Fact]
    public async Task OwnFailure_OfACancelledAttempt_IsThrownAsItOccurred()
    {
        var (connection, id) = await SeedDamagedAsync();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var run = new Run(Point.Saved, Ending.InsideAnother, caller, () =>
            new IOException("refused")
        );
        await using var container = Scripted(connection, run.Script, run.Faults, run.Waiting);

        var thrown = await Record.ExceptionAsync(() =>
            Executor(container, run.Scope).RegenerateAsync(id, new(), caller.Token)
        );

        Assert.Same(Assert.Single(run.Faults.Thrown), thrown);
        Assert.Empty(run.GivenUp);
        await AssertNothingStoredAsync(run, connection, id);
    }

    // Where the application's code runs before the transaction begins.
    public enum Setup
    {
        FirstScope = 1,
        AttemptsScope = 2,
        Context = 3,
        Rebuilder = 4,
    }

    // Without retries, the first scope is the attempt's.
    public static TheoryData<Setup, bool> Setups =>
        new()
        {
            { Setup.FirstScope, false },
            { Setup.Context, false },
            { Setup.Rebuilder, false },
            { Setup.FirstScope, true },
            { Setup.AttemptsScope, true },
            { Setup.Context, true },
            { Setup.Rebuilder, true },
        };

    [Theory]
    [MemberData(nameof(Setups))]
    public async Task DatabaseFailure_OfACancelledSetup_IsInsideTheCallersCancellation(
        Setup setup,
        bool retries
    )
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var failure = Provider.TransientFailure();

        var thrown = await SetUpAsync(setup, retries, caller, failure);

        AssertCallers(failure, thrown, caller.Token);
    }

    // The same for a failure of the application's own around the driver's.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WrappedDatabaseFailure_OfACancelledSetup_IsInsideTheCallersCancellation(
        bool retries
    )
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var failure = new InvalidDataException("refused", Provider.TransientFailure());

        var thrown = await SetUpAsync(Setup.FirstScope, retries, caller, failure);

        AssertCallers(failure, thrown, caller.Token);
    }

    [Theory]
    [MemberData(nameof(Setups))]
    public async Task ForeignCancellation_OfACancelledSetup_IsInsideTheCallersCancellation(
        Setup setup,
        bool retries
    )
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var failure = new OperationCanceledException(new CancellationToken(canceled: true));

        var thrown = await SetUpAsync(setup, retries, caller, failure);

        AssertCallers(failure, thrown, caller.Token);
    }

    [Theory]
    [MemberData(nameof(Setups))]
    public async Task OwnFailure_OfACancelledSetup_IsThrownAsItOccurred(Setup setup, bool retries)
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var failure = new IOException("refused");

        var thrown = await SetUpAsync(setup, retries, caller, failure);

        Assert.Same(failure, thrown);
    }

    // The failure makes the commit uncertain; the cancellation alone would not.
    [Fact]
    public async Task FailedCommit_WithTheCallerCancelling_IsThrownAsUnconfirmed()
    {
        var (connection, id) = await SeedDamagedAsync();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var run = new Run(Point.Committing, Ending.InsideAnother, caller);
        await using var container = Scripted(connection, run.Script, run.Faults, run.Waiting);

        var uncertain = await Assert.ThrowsAsync<CommitNotConfirmedException>(() =>
            Executor(container, run.Scope).RegenerateAsync(id, new(), caller.Token)
        );

        Assert.True(caller.IsCancellationRequested);
        Assert.Same(Assert.Single(run.Faults.Thrown), uncertain.InnerException);
        Assert.Empty(run.GivenUp);
        Assert.Equal(1, run.Faults.Commits);
        AssertScopes(run);
    }

    [Theory]
    [MemberData(nameof(AfterTheEnd))]
    public async Task Cancellation_AfterAnAcknowledgedCommit_KeepsTheResult(
        Point point,
        Ending ending
    )
    {
        var (connection, id) = await SeedDamagedAsync();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var run = new Run(point, ending, caller);
        await using var container = Scripted(connection, run.Script, run.Faults, run.Waiting);

        var result = await Executor(container, run.Scope).RegenerateAsync(id, new(), caller.Token);

        Assert.Equal(AggregateRegenerationStatus.Completed, result.Status);
        Assert.Same(Assert.Single(run.GivenUp), result.CleanupFailure);
        Assert.Equal(1, run.Faults.Commits);
        AssertScopes(run);
        await AssertCommittedAsync(Provider, connection, id, Repaired);
    }

    // Nothing was committed, so a strategy that fails over the cancellation leaves no result. A failed
    // disposal of the strategy's own scope is then a second cause.
    [Theory]
    [MemberData(nameof(AfterTheEndWithCleanup))]
    public async Task Cancellation_AfterAnUnknownStream_IsThrownAsTheCallersWhenTheStrategyFails(
        Point point,
        Ending ending,
        bool cleanupFails
    )
    {
        var (connection, _) = await SeedDamagedAsync();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var run = new Run(point, ending, caller);
        await using var container = Scripted(
            connection,
            run.Script,
            run.Faults,
            run.Waiting,
            services => services.AddScoped<CleanupFailure>()
        );
        AggregateRegenerationResult? result = null;

        var thrown = await Record.ExceptionAsync(async () =>
            result = await Executor(container, scope =>
                {
                    run.Scope(scope);
                    if (cleanupFails && run.Contexts.Count == 1)
                        _ = scope.GetRequiredService<CleanupFailure>();
                })
                .RegenerateAsync(Guid.NewGuid(), new(), caller.Token)
        );

        var givenUp = Assert.Single(run.GivenUp);
        if (givenUp is null && cleanupFails)
            Assert.IsType<IOException>(thrown);
        else if (givenUp is null)
            Assert.Equal(AggregateRegenerationStatus.NotFound, result?.Status);
        else if (cleanupFails)
        {
            var cancelled = Assert.IsAssignableFrom<OperationCanceledException>(thrown);
            Assert.Equal(caller.Token, cancelled.CancellationToken);
            var causes = Assert
                .IsType<AggregateException>(cancelled.InnerException)
                .InnerExceptions;
            Assert.Equal(2, causes.Count);
            Assert.Same(givenUp, causes[0]);
            Assert.IsType<IOException>(causes[1]);
        }
        else
            AssertCallers(givenUp, thrown, caller.Token);

        AssertScopes(run);
    }

    // A cancellation that names the caller's token already passes through. Any other exception is the
    // cause of one.
    private static void AssertCallers(Exception? cause, Exception? thrown, CancellationToken caller)
    {
        var cancelled = Assert.IsAssignableFrom<OperationCanceledException>(thrown);
        Assert.Equal(caller, cancelled.CancellationToken);
        Assert.Same(
            cause,
            cause is OperationCanceledException own && own.CancellationToken == caller
                ? cancelled
                : cancelled.InnerException
        );
    }

    private async Task AssertNothingStoredAsync(Run run, string connection, Guid id)
    {
        Assert.Equal(0, run.Faults.Commits);
        AssertScopes(run);
        await AssertCommittedAsync(Provider, connection, id, Damaged);
    }

    // The strategy's own scope, and one for each attempt that started before the cancellation.
    private static void AssertScopes(Run run)
    {
        int expected = run.Point switch
        {
            < Point.FirstAttemptsScope => 1,
            < Point.SecondAttemptsScope => 2,
            < Point.Committing => 3,
            _ => 2,
        };
        Assert.Equal(expected, run.Contexts.Count);
        AssertDisposed(run.Contexts);
    }

    // Cancels the caller and fails in one place of the setup. Returns what the caller gets.
    private async Task<Exception?> SetUpAsync(
        Setup setup,
        bool retries,
        CancellationTokenSource caller,
        Exception failure
    )
    {
        var (connection, id) = await SeedDamagedAsync();
        var faults = Faultless();
        int scopes = 0;
        await using var container = Scripted(
            connection,
            new() { RetriesOnFailure = () => retries },
            faults,
            register: services =>
            {
                if (setup == Setup.Rebuilder)
                    services.AddScoped<IAggregateRebuilder<Ledger>>(_ => throw Fail());

                if (setup == Setup.Context)
                    services.AddScoped<LedgerDatabase>(scope =>
                        scopes == (retries ? 2 : 1)
                            ? throw Fail()
                            : ActivatorUtilities.CreateInstance<LedgerDatabase>(scope)
                    );
            }
        );

        var thrown = await Record.ExceptionAsync(() =>
            Executor(container, _ =>
                {
                    scopes++;
                    if (
                        (setup == Setup.FirstScope && scopes == 1)
                        || (setup == Setup.AttemptsScope && scopes == 2)
                    )
                        throw Fail();
                })
                .RegenerateAsync(id, new(), caller.Token)
        );

        Assert.True(caller.IsCancellationRequested);
        Assert.Equal(retries && setup != Setup.FirstScope ? 2 : 1, scopes);
        Assert.Empty(faults.Begun);
        return thrown;

        Exception Fail()
        {
            caller.Cancel();
            return failure;
        }
    }

    // One regeneration that the caller cancels at the point.
    private sealed class Run
    {
        private readonly CancellationTokenSource _caller;
        private int _calls;
        private int _judged;

        public Run(
            Point point,
            Ending ending,
            CancellationTokenSource caller,
            Func<Exception>? failure = null
        )
        {
            Point = point;
            _caller = caller;
            Faults = new(
                point switch
                {
                    Point.Begun => FaultPoint.Begun,
                    Point.Read => FaultPoint.Read,
                    Point.Saving => FaultPoint.Saving,
                    Point.Committing => FaultPoint.NotCommitted,
                    _ => FaultPoint.Saved,
                },
                () => Fail(failure),
                // The first attempt fails by itself where the cancellation comes after it.
                point switch
                {
                    Point.Begun or Point.Read or Point.Saving or Point.Saved => 1,
                    Point.SecondAttemptSaved or Point.LastFailureJudged => 2,
                    > Point.Saved and <= Point.Committing => 1,
                    _ => 0,
                }
            );
            Script = new()
            {
                Repeats = _ =>
                {
                    _judged++;
                    if (_judged == 1)
                        CancelAt(Point.FirstFailureJudged);

                    if (_judged == 2)
                        CancelAt(Point.LastFailureJudged);

                    return true;
                },
                BeforeOperation = () =>
                {
                    _calls++;
                    if (_calls == 1)
                        CancelAt(Point.BeforeTheFirstCall);

                    if (_calls == 2)
                        CancelAt(Point.BeforeTheSecondCall);
                },
                AfterOperation = () => CancelAndThrowAt(Point.AfterTheOperation),
                AfterExecution = () => CancelAndThrowAt(Point.AfterTheStrategy),
                GivesUpWith = failed =>
                {
                    var thrown = ending switch
                    {
                        Ending.InsideAnother => new InvalidOperationException("Gave up.", failed),
                        Ending.WithoutTheCause => new InvalidOperationException("Gave up."),
                        Ending.InAnAggregate => new AggregateException([.. Faults.Thrown, failed]),
                        Ending.WithAnotherToken => new OperationCanceledException("Gave up."),
                        Ending.AsTheLastFailure => Faults.Thrown[^1],
                        Ending.AsASuccess => null,
                        _ => failed,
                    };
                    GivenUp.Add(thrown);
                    return thrown;
                },
            };
        }

        public Point Point { get; }

        public TransactionFaults Faults { get; }

        // What the strategy threw each time it gave up, or null when it hid the failure.
        public List<Exception?> GivenUp { get; } = [];

        public StrategyScript Script { get; }

        // EF reports the retry once an attempt has failed and before it waits for the next one.
        public void Waiting() => CancelAt(Point.Waiting);

        // The context of each scope that the operation created.
        public List<DbContext> Contexts { get; } = [];

        public void Scope(IServiceProvider scope)
        {
            Contexts.Add(scope.GetRequiredService<LedgerDatabase>());
            CancelAt(
                Contexts.Count switch
                {
                    1 => Point.StrategyScope,
                    2 => Point.FirstAttemptsScope,
                    _ => Point.SecondAttemptsScope,
                }
            );
        }

        private Exception Fail(Func<Exception>? failure)
        {
            bool cancels = Point switch
            {
                Point.SecondAttemptSaved => Faults.Thrown.Count == 1,
                < Point.FirstFailureJudged or Point.Committing => true,
                _ => false,
            };
            if (!cancels)
                return new IOException("refused");

            _caller.Cancel();
            return failure?.Invoke() ?? new OperationCanceledException(_caller.Token);
        }

        private void CancelAt(Point point)
        {
            if (point == Point)
                _caller.Cancel();
        }

        private void CancelAndThrowAt(Point point)
        {
            if (point != Point)
                return;

            _caller.Cancel();
            throw new OperationCanceledException(_caller.Token);
        }
    }
}
