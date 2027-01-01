using Gloaming.EventSourcing.EventStoreBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.Sqlite.Tests;

// The caller cancels only while a scope is disposed. Whether the caller had cancelled is read when
// something fails, so this changes nothing about a failure that came before it.
public sealed class CleanupCancellationTests(SqliteFixture sqlite)
    : ScriptedRegenerationProof(sqlite)
{
    public enum Failure
    {
        OfTheDatabase = 1,
        ForeignCancellation = 2,
        OfItsOwn = 3,
    }

    public static MatrixTheoryData<Failure, bool> Failures =>
        new(Enum.GetValues<Failure>(), [false, true]);

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task Cancellation_WhileAFailedAttemptIsDisposed_LeavesTheFailureAsItOccurred(
        Failure kind,
        bool retries
    )
    {
        var failure = Create(kind);

        var (thrown, scopes) = await RunAsync(
            new() { RetriesOnFailure = () => retries },
            rebuild: () => throw failure,
            cancellingScope: retries ? 2 : 1
        );

        Assert.Same(failure, thrown);
        // The cancellation still prevents a repeat.
        Assert.Equal(retries ? 2 : 1, scopes);
    }

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task Cancellation_WhileAFailedSetupIsDisposed_LeavesTheFailureAsItOccurred(
        Failure kind,
        bool retries
    )
    {
        var failure = Create(kind);

        var (thrown, scopes) = await RunAsync(
            new() { RetriesOnFailure = () => retries },
            construct: () => throw failure,
            cancellingScope: retries ? 2 : 1
        );

        Assert.Same(failure, thrown);
        Assert.Equal(retries ? 2 : 1, scopes);
    }

    [Theory]
    [MemberData(nameof(AllFailures))]
    public async Task Cancellation_WhileTheStrategysScopeIsDisposed_LeavesTheLastAttemptsFailure(
        Failure kind
    )
    {
        var failure = Create(kind);

        var (thrown, scopes) = await RunAsync(
            new() { Repeats = _ => false },
            rebuild: () => throw failure,
            cancellingScope: 1
        );

        Assert.Same(failure, thrown);
        Assert.Equal(2, scopes);
    }

    [Theory]
    [MemberData(nameof(AllFailures))]
    public async Task Cancellation_WhileTheStrategysScopeIsDisposed_LeavesTheStrategysFailure(
        Failure kind
    )
    {
        var failure = Create(kind);

        var (thrown, _) = await RunAsync(
            new() { AfterExecution = () => throw failure },
            rebuild: () => null,
            cancellingScope: 1
        );

        Assert.Same(failure, thrown);
    }

    // Here the strategy fails after the cancellation.
    [Fact]
    public async Task Cancellation_WhileAnEndedAttemptIsDisposed_ComesBeforeTheStrategysFailure()
    {
        var failure = Create(Failure.OfItsOwn);

        var (thrown, _) = await RunAsync(
            new() { AfterExecution = () => throw failure },
            rebuild: () => null,
            cancellingScope: 2
        );

        Assert.Same(failure, Assert.IsType<OperationCanceledException>(thrown).InnerException);
    }

    public static TheoryData<Failure> AllFailures => [.. Enum.GetValues<Failure>()];

    private Exception Create(Failure kind) =>
        kind switch
        {
            Failure.OfTheDatabase => Provider.TransientFailure(),
            Failure.ForeignCancellation => new OperationCanceledException(
                new CancellationToken(canceled: true)
            ),
            _ => new IOException("refused"),
        };

    // Runs a regeneration in which the disposal of one scope cancels the caller. Returns what the
    // caller got, and how many scopes there were.
    private async Task<(Exception? Thrown, int Scopes)> RunAsync(
        StrategyScript script,
        int cancellingScope,
        Func<AggregateRebuildResult?>? rebuild = null,
        Action? construct = null
    )
    {
        var (connection, id) = await SeedDamagedAsync();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var faults = Faultless();
        bool cancelledEarly = false;
        int scopes = 0;
        await using var container = Scripted(connection, script, faults, register: services =>
        {
            services.AddScoped(_ => new CancellingDisposal(caller));
            services.AddScoped<IAggregateRebuilder<Ledger>>(_ =>
            {
                construct?.Invoke();
                return new DelegateRebuilder(
                    (_, token) =>
                    {
                        cancelledEarly |= token.IsCancellationRequested;
                        return Task.FromResult(rebuild!());
                    }
                );
            });
        });

        var thrown = await Record.ExceptionAsync(() =>
            Executor(container, scope =>
                {
                    if (++scopes == cancellingScope)
                        _ = scope.GetRequiredService<CancellingDisposal>();
                })
                .RegenerateAsync(id, new(), caller.Token)
        );

        Assert.False(cancelledEarly);
        Assert.True(caller.IsCancellationRequested);
        Assert.Equal(0, faults.Commits);
        return (thrown, scopes);
    }

    private sealed class CancellingDisposal(CancellationTokenSource caller) : IDisposable
    {
        public void Dispose() => caller.Cancel();
    }
}
