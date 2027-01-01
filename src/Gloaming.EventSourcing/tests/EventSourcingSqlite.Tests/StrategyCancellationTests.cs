using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.EventStoreBehaviour;
using Gloaming.EventSourcing.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.Sqlite.Tests;

// Every point at which the caller can cancel, with every way in which a strategy can end. The strategy
// repeats each failure once, a cancellation too.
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
        AsTheLastFailure,
        AsASuccess,
    }

    private static readonly Ending[] Endings = Enum.GetValues<Ending>();

    public static MatrixTheoryData<Point, Ending> BeforeTheCommit =>
        new(Enum.GetValues<Point>().Where(point => point < Point.Committing), Endings);

    public static MatrixTheoryData<Point, Ending> AfterTheEnd =>
        new([Point.AfterTheOperation, Point.AfterTheStrategy], Endings);

    public static TheoryData<Ending> AllEndings => [.. Endings];

    [Theory]
    [MemberData(nameof(BeforeTheCommit))]
    public async Task Cancellation_BeforeTheCommit_IsThrownAsTheCallersAndStartsNoOtherAttempt(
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

        var cancelled = Assert.IsAssignableFrom<OperationCanceledException>(thrown);
        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.Equal(Scopes(point), run.Contexts.Count);
        Assert.Equal(0, run.Faults.Commits);
        AssertDisposed(run.Contexts);
        await AssertCommittedAsync(Provider, connection, id, Damaged);
    }

    // A failure of the attempt's own, with the cancellation already requested, stays what it is.
    [Theory]
    [MemberData(nameof(AllEndings))]
    public async Task OwnFailure_OfACancelledAttempt_IsThrownAsItOccurred(Ending ending)
    {
        var (connection, id) = await SeedDamagedAsync();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var run = new Run(Point.Saved, ending, caller, () => new IOException("refused"));
        await using var container = Scripted(connection, run.Script, run.Faults, run.Waiting);

        var thrown = await Record.ExceptionAsync(() =>
            Executor(container, run.Scope).RegenerateAsync(id, new(), caller.Token)
        );

        Assert.Same(Assert.Single(run.Faults.Thrown), thrown);
        Assert.Equal(2, run.Contexts.Count);
        AssertDisposed(run.Contexts);
    }

    [Theory]
    [MemberData(nameof(AllEndings))]
    public async Task Cancellation_DuringTheCommit_LeavesItUnconfirmed(Ending ending)
    {
        var (connection, id) = await SeedDamagedAsync();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var run = new Run(Point.Committing, ending, caller);
        await using var container = Scripted(connection, run.Script, run.Faults, run.Waiting);

        var uncertain = await Assert.ThrowsAsync<CommitNotConfirmedException>(() =>
            Executor(container, run.Scope).RegenerateAsync(id, new(), caller.Token)
        );

        Assert.Same(Assert.Single(run.Faults.Thrown), uncertain.InnerException);
        Assert.Equal(1, run.Faults.Commits);
        Assert.Equal(2, run.Contexts.Count);
        AssertDisposed(run.Contexts);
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
        Assert.Equal(ending == Ending.AsASuccess, result.CleanupFailure is null);
        Assert.Equal(1, run.Faults.Commits);
        Assert.Equal(2, run.Contexts.Count);
        AssertDisposed(run.Contexts);
        await AssertCommittedAsync(Provider, connection, id, Repaired);
    }

    // Nothing was committed, so a strategy that fails over the cancellation leaves no result.
    [Theory]
    [MemberData(nameof(AfterTheEnd))]
    public async Task Cancellation_AfterAnUnknownStream_IsThrownAsTheCallersWhenTheStrategyFails(
        Point point,
        Ending ending
    )
    {
        var (connection, _) = await SeedDamagedAsync();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var run = new Run(point, ending, caller);
        await using var container = Scripted(connection, run.Script, run.Faults, run.Waiting);
        AggregateRegenerationResult? result = null;

        var thrown = await Record.ExceptionAsync(async () =>
            result = await Executor(container, run.Scope)
                .RegenerateAsync(Guid.NewGuid(), new(), caller.Token)
        );

        if (ending == Ending.AsASuccess)
            Assert.Equal(AggregateRegenerationStatus.NotFound, result?.Status);
        else
            Assert.Equal(
                caller.Token,
                Assert.IsAssignableFrom<OperationCanceledException>(thrown).CancellationToken
            );

        Assert.Equal(2, run.Contexts.Count);
        AssertDisposed(run.Contexts);
    }

    // The strategy's own scope, and one for each attempt that started before the cancellation.
    private static int Scopes(Point point) =>
        point switch
        {
            < Point.FirstAttemptsScope => 1,
            < Point.SecondAttemptsScope => 2,
            _ => 3,
        };

    // One regeneration that the caller cancels at the point.
    private sealed class Run
    {
        private readonly Point _point;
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
            _point = point;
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
                    Point.Committing => 1,
                    Point.SecondAttemptSaved or Point.LastFailureJudged => 2,
                    > Point.Saved and < Point.Committing => 1,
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
                    ending switch
                    {
                        Ending.InsideAnother => new InvalidOperationException("Gave up.", failed),
                        Ending.WithoutTheCause => new InvalidOperationException("Gave up."),
                        Ending.InAnAggregate => new AggregateException([.. Faults.Thrown, failed]),
                        Ending.WithAnotherToken => new OperationCanceledException("Gave up."),
                        Ending.AsTheLastFailure => Faults.Thrown.LastOrDefault() ?? failed,
                        Ending.AsASuccess => null,
                        _ => failed,
                    },
            };
        }

        public TransactionFaults Faults { get; }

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
            bool cancels = _point switch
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
            if (point == _point)
                _caller.Cancel();
        }

        private void CancelAndThrowAt(Point point)
        {
            if (point != _point)
                return;

            _caller.Cancel();
            throw new OperationCanceledException(_caller.Token);
        }
    }
}
