using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.EventStoreBehaviour;
using Gloaming.EventSourcing.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.Sqlite.Tests;

// Execution strategies of the application's own, which can repeat what EF's strategies leave alone, and
// can fail themselves after the operation ended.
public sealed class CustomStrategyTests(SqliteFixture sqlite) : ScriptedRegenerationProof(sqlite)
{
    [Theory]
    [InlineData(FaultPoint.NotCommitted)]
    [InlineData(FaultPoint.Committed)]
    public async Task UnconfirmedCommit_UnderAStrategyThatRepeatsEveryFailure_IsNotRepeated(
        FaultPoint point
    )
    {
        var (connection, id) = await SeedDamagedAsync();
        var faults = new TransactionFaults(point, Provider.TransientFailure);
        await using var container = Scripted(connection, new(), faults);

        await Assert.ThrowsAsync<CommitNotConfirmedException>(() =>
            Executor(container).RegenerateAsync(id, new(), Token)
        );

        Assert.Single(faults.Begun);
        Assert.Equal(1, faults.Commits);
    }

    // The control: the same strategy does repeat what fails before the commit.
    [Fact]
    public async Task FailureBeforeTheCommit_UnderAStrategyThatRepeatsEveryFailure_IsRepeated()
    {
        var (connection, id) = await SeedDamagedAsync();
        var faults = new TransactionFaults(FaultPoint.Saved, () => new IOException("refused"));
        await using var container = Scripted(connection, new(), faults);

        var result = await Executor(container).RegenerateAsync(id, new(), Token);

        Assert.Equal(AggregateRegenerationStatus.Completed, result.Status);
        Assert.Equal(2, faults.Begun.Count);
    }

    // The strategy repeats only its own failure, and so calls the operation again after the commit.
    [Theory]
    [InlineData(FaultPoint.NotCommitted, StrategyFault.OnceInTheLoop)]
    [InlineData(FaultPoint.NotCommitted, StrategyFault.AlwaysInTheLoop)]
    [InlineData(FaultPoint.NotCommitted, StrategyFault.AfterTheLoop)]
    [InlineData(FaultPoint.NotCommitted, StrategyFault.LateCancellation)]
    [InlineData(FaultPoint.Committed, StrategyFault.OnceInTheLoop)]
    [InlineData(FaultPoint.Committed, StrategyFault.AlwaysInTheLoop)]
    [InlineData(FaultPoint.Committed, StrategyFault.AfterTheLoop)]
    [InlineData(FaultPoint.Committed, StrategyFault.LateCancellation)]
    public async Task StrategyFailure_AfterAnUnconfirmedCommit_NeitherRepeatsNorHidesIt(
        FaultPoint point,
        StrategyFault fault
    )
    {
        var (connection, id) = await SeedDamagedAsync();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var faults = new TransactionFaults(point, Provider.TransientFailure);
        await using var container = Scripted(connection, Script(fault, caller, []), faults);

        var uncertain = await Assert.ThrowsAsync<CommitNotConfirmedException>(() =>
            Executor(container).RegenerateAsync(id, new(), caller.Token)
        );

        Assert.Same(Assert.Single(faults.Thrown), uncertain.InnerException);
        Assert.Single(faults.Begun);
        Assert.Equal(1, faults.Commits);
        await AssertCommittedAsync(
            Provider,
            connection,
            id,
            point == FaultPoint.Committed ? Repaired : Damaged
        );
    }

    // The commit is acknowledged, so a failure that the strategy ends with is no more than a cleanup
    // failure. One that the strategy repeated away leaves no trace.
    [Theory]
    [InlineData(StrategyFault.OnceInTheLoop)]
    [InlineData(StrategyFault.AlwaysInTheLoop)]
    [InlineData(StrategyFault.AfterTheLoop)]
    [InlineData(StrategyFault.LateCancellation)]
    public async Task StrategyFailure_AfterAnAcknowledgedCommit_IsReturnedAsACleanupFailure(
        StrategyFault fault
    )
    {
        var (connection, id) = await SeedDamagedAsync();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var faults = Faultless();
        var thrown = new List<Exception>();
        await using var container = Scripted(connection, Script(fault, caller, thrown), faults);

        var result = await Executor(container).RegenerateAsync(id, new(), caller.Token);

        Assert.Equal(AggregateRegenerationStatus.Completed, result.Status);
        AssertStrategys(fault, thrown, result.CleanupFailure);
        Assert.Single(faults.Begun);
        Assert.Equal(1, faults.Commits);
        await AssertCommittedAsync(Provider, connection, id, Repaired);
    }

    // Nothing was committed, so the strategy's failure is thrown, as a cleanup failure is.
    [Theory]
    [InlineData(StrategyFault.OnceInTheLoop)]
    [InlineData(StrategyFault.AlwaysInTheLoop)]
    [InlineData(StrategyFault.AfterTheLoop)]
    [InlineData(StrategyFault.LateCancellation)]
    public async Task StrategyFailure_AfterAnUnknownStream_IsThrownWithoutARepeat(
        StrategyFault fault
    )
    {
        var (connection, _) = await SeedDamagedAsync();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var faults = Faultless();
        var thrown = new List<Exception>();
        await using var container = Scripted(connection, Script(fault, caller, thrown), faults);
        AggregateRegenerationResult? result = null;

        var failure = await Record.ExceptionAsync(async () =>
            result = await Executor(container).RegenerateAsync(Guid.NewGuid(), new(), caller.Token)
        );

        AssertStrategys(fault, thrown, failure);
        Assert.Equal(
            fault == StrategyFault.OnceInTheLoop ? AggregateRegenerationStatus.NotFound : null,
            result?.Status
        );
        Assert.Single(faults.Begun);
        Assert.Equal(0, faults.Commits);
    }

    // The second attempt ended, so the failure of the first one no longer counts.
    [Fact]
    public async Task StrategyFailure_AfterARepeatOfAnUnknownStream_IsThrownInsteadOfTheFirstFailure()
    {
        var (connection, _) = await SeedDamagedAsync();
        var failure = new IOException("The strategy failed.");
        var faults = new TransactionFaults(FaultPoint.Begun, Provider.TransientFailure);
        await using var container = Scripted(
            connection,
            new() { AfterExecution = () => throw failure },
            faults
        );

        var thrown = await Record.ExceptionAsync(() =>
            Executor(container).RegenerateAsync(Guid.NewGuid(), new(), Token)
        );

        Assert.Same(failure, thrown);
        Assert.Single(faults.Thrown);
        Assert.Equal(2, faults.Begun.Count);
    }

    // The strategy would repeat the cancellation too, and wraps what it gives up on.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Cancellation_InsideAnAttempt_IsThrownAsTheCallersAndStartsNoOther(
        int cancelledAttempt
    )
    {
        var (connection, id) = await SeedDamagedAsync();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        int saves = 0;
        OperationCanceledException? cancellation = null;
        var native = new SaveObservation(Isolation) { BeforeSave = FailAsync };
        await using var container = Scripted(connection, new(), native);

        var thrown = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            Executor(container).RegenerateAsync(id, new(), caller.Token)
        );

        Assert.Same(cancellation, thrown);
        Assert.Equal(caller.Token, thrown.CancellationToken);
        Assert.Equal(cancelledAttempt, native.Contexts.Count);
        AssertDisposed(native.Contexts);
        await AssertCommittedAsync(Provider, connection, id, Damaged);

        async Task FailAsync()
        {
            if (++saves < cancelledAttempt)
                throw new IOException("refused");

            await caller.CancelAsync();
            throw cancellation = new OperationCanceledException(caller.Token);
        }
    }

    // What the strategy makes of the failure that it gives up on doesn't reach the caller.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExhaustedRetries_UnderAStrategyOfItsOwn_ThrowTheLastAttemptsFailure(
        bool wraps
    )
    {
        var (connection, id) = await SeedDamagedAsync();
        var faults = new TransactionFaults(
            FaultPoint.Saving,
            () => new IOException("refused"),
            count: int.MaxValue
        );
        await using var container = Scripted(
            connection,
            new()
            {
                GivesUpWith = failure =>
                    wraps
                        ? new InvalidOperationException("The strategy gave up.", failure)
                        : failure,
            },
            faults
        );

        var thrown = await Record.ExceptionAsync(() =>
            Executor(container).RegenerateAsync(id, new(), Token)
        );

        Assert.Equal(2, faults.Thrown.Count);
        Assert.Same(faults.Thrown[^1], thrown);
        Assert.Contains(nameof(TransactionFaults), thrown!.StackTrace, StringComparison.Ordinal);
    }

    // EF reads the property itself as it creates the context's services. The failure starts after that.
    [Fact]
    public async Task RetriesOnFailure_ThatThrows_IsThrownAndLeavesNoScopeBehind()
    {
        var (connection, id) = await SeedDamagedAsync();
        var failure = new IOException("refused");
        bool refuses = false;
        await using var container = Scripted(
            connection,
            new() { RetriesOnFailure = () => refuses ? throw failure : true },
            Faultless()
        );
        var contexts = new List<DbContext>();

        var thrown = await Record.ExceptionAsync(() =>
            Executor(container, scope =>
                {
                    var context = scope.GetRequiredService<LedgerDatabase>();
                    contexts.Add(context);
                    _ = context.Database.CreateExecutionStrategy();
                    refuses = true;
                })
                .RegenerateAsync(id, new(), Token)
        );

        Assert.Same(failure, thrown);
        Assert.Single(contexts);
        AssertDisposed(contexts);
    }

    // The strategy's failure arrives as it threw it, so with EF's exception for exhausted retries
    // where it repeated its own failure to the end.
    private static void AssertStrategys(
        StrategyFault fault,
        List<Exception> thrown,
        Exception? reported
    )
    {
        if (fault == StrategyFault.OnceInTheLoop)
            Assert.Null(reported);
        else if (fault == StrategyFault.AlwaysInTheLoop)
            Assert.Same(
                thrown[^1],
                Assert.IsType<RetryLimitExceededException>(reported).InnerException
            );
        else
            Assert.Same(thrown[^1], reported);
    }

    // When the strategy itself fails.
    public enum StrategyFault
    {
        OnceInTheLoop = 1,
        AlwaysInTheLoop = 2,
        AfterTheLoop = 3,
        LateCancellation = 4,
    }

    private static StrategyScript Script(
        StrategyFault fault,
        CancellationTokenSource caller,
        List<Exception> thrown
    )
    {
        return fault switch
        {
            StrategyFault.OnceInTheLoop => InTheLoop(1),
            StrategyFault.AlwaysInTheLoop => InTheLoop(int.MaxValue),
            StrategyFault.AfterTheLoop => new() { AfterExecution = Fail },
            _ => new() { AfterExecution = Cancel },
        };

        StrategyScript InTheLoop(int count)
        {
            int failed = 0;
            return new()
            {
                Repeats = failure => failure is IOException,
                AfterOperation = () =>
                {
                    if (failed++ < count)
                        Fail();
                },
            };
        }

        void Fail() => Throw(new IOException("The strategy failed."));

        void Cancel()
        {
            caller.Cancel();
            Throw(new OperationCanceledException(caller.Token));
        }

        void Throw(Exception failure)
        {
            thrown.Add(failure);
            throw failure;
        }
    }
}
