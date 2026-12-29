using System.Data.Common;
using Gloaming.AdoNet.StorageAuthoring;

namespace Gloaming.AdoNet.Tests;

public sealed class DriverCallCancellationTests
{
    private static readonly CancellationToken Cancelled = new(canceled: true);

    public static TheoryData<Exception> DriverFailures =>
        [
            new DatabaseFailure(),
            new InvalidOperationException("the command was cancelled"),
            new OperationCanceledException(),
            new OperationCanceledException(OtherToken()),
            new TaskCanceledException("wrapped", new DatabaseFailure()),
        ];

    public static TheoryData<Exception> OtherFailures =>
        [
            new ArgumentException("refused"),
            new IOException("wrapped", new DatabaseFailure()),
            new OperationCanceledException("the caller's", new DatabaseFailure(), Cancelled),
        ];

    [Theory]
    [MemberData(nameof(DriverFailures))]
    public async Task DriverFailure_AfterTheCallerCancelled_BecomesTheCallersCancellation(
        Exception failure
    )
    {
        var thrown = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            DriverCallCancellation.AwaitAndTranslateAsync(Task.FromException(failure), Cancelled)
        );

        Assert.Equal(Cancelled, thrown.CancellationToken);
        Assert.Same(failure, thrown.InnerException);
    }

    [Theory]
    [MemberData(nameof(OtherFailures))]
    public async Task OtherFailure_AfterTheCallerCancelled_IsThrownUnchanged(Exception failure)
    {
        var thrown = await Record.ExceptionAsync(() =>
            DriverCallCancellation.AwaitAndTranslateAsync(Task.FromException(failure), Cancelled)
        );

        Assert.Same(failure, thrown);
    }

    [Theory]
    [MemberData(nameof(DriverFailures))]
    public async Task DriverFailure_WithoutACancellation_IsThrownUnchanged(Exception failure)
    {
        using var caller = new CancellationTokenSource();

        var thrown = await Record.ExceptionAsync(() =>
            DriverCallCancellation.AwaitAndTranslateAsync(Task.FromException(failure), caller.Token)
        );

        Assert.Same(failure, thrown);
    }

    [Fact]
    public async Task CallWithAResult_AfterTheCallerCancelled_ReportsAFailureAlike()
    {
        var failure = new DatabaseFailure();

        var thrown = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            DriverCallCancellation.AwaitAndTranslateAsync(
                Task.FromException<int>(failure),
                Cancelled
            )
        );

        Assert.Equal(Cancelled, thrown.CancellationToken);
        Assert.Same(failure, thrown.InnerException);
    }

    [Fact]
    public async Task CompletedCall_AfterALateCancellation_KeepsItsResult()
    {
        await DriverCallCancellation.AwaitAndTranslateAsync(Task.CompletedTask, Cancelled);

        Assert.Equal(
            7,
            await DriverCallCancellation.AwaitAndTranslateAsync(Task.FromResult(7), Cancelled)
        );
    }

    // The caller starts the call, so what it throws before its task never reaches the helper.
    [Fact]
    public async Task Failure_BeforeTheCallReturnedItsTask_IsThrownUnchanged()
    {
        var failure = new DatabaseFailure();

        var thrown = await Record.ExceptionAsync(() =>
            DriverCallCancellation.AwaitAndTranslateAsync(Start(), Cancelled)
        );

        Assert.Same(failure, thrown);

        Task Start() => throw failure;
    }

    [Fact]
    public async Task Call_ThatIsNull_IsRefused()
    {
        await Assert.ThrowsAsync<ArgumentNullException>("driverCall", () =>
            DriverCallCancellation.AwaitAndTranslateAsync(null!, Cancelled)
        );
        await Assert.ThrowsAsync<ArgumentNullException>("driverCall", () =>
            DriverCallCancellation.AwaitAndTranslateAsync<int>(null!, Cancelled)
        );
    }

    // Each method that makes the call itself.
    private static readonly Dictionary<
        string,
        Func<DbCommand, DbDataReader, CancellationToken, Task>
    > Calls = new()
    {
        {
            "ExecuteNonQueryAsync",
            (command, reader, token) => DriverCallCancellation.ExecuteNonQueryAsync(command, token)
        },
        {
            "ExecuteScalarAsync",
            (command, reader, token) => DriverCallCancellation.ExecuteScalarAsync(command, token)
        },
    };

    public static TheoryData<string> CallNames => [.. Calls.Keys];

    public static TheoryData<string, bool> CallsAndTheirFailures =>
        new(Calls.Keys.SelectMany(call => new[] { (call, true), (call, false) }));

    [Theory]
    [MemberData(nameof(CallsAndTheirFailures))]
    public async Task DriverCall_FailingAfterItCancelledTheCaller_BecomesTheCallersCancellation(
        string call,
        bool inItsTask
    )
    {
        using var caller = new CancellationTokenSource();
        var failure = new DatabaseFailure();

        var thrown = Assert.IsType<OperationCanceledException>(
            await FailAsync(call, failure, inItsTask, caller)
        );

        Assert.Equal(caller.Token, thrown.CancellationToken);
        Assert.Same(failure, thrown.InnerException);
    }

    // The rules of the two helpers part at this exception, so it shows which one a method follows.
    [Theory]
    [MemberData(nameof(CallNames))]
    public async Task InvalidOperation_OfADriverCallAfterTheCallerCancelled_BecomesTheCallersCancellation(
        string call
    )
    {
        var failure = new InvalidOperationException("the command was cancelled");

        var thrown = await FailAsync(call, failure, inItsTask: true);

        Assert.Same(failure, Assert.IsType<OperationCanceledException>(thrown).InnerException);
    }

    [Fact]
    public async Task DriverCalls_ThatSucceed_ReturnTheAnswerAndPassTheCallersToken()
    {
        using var caller = new CancellationTokenSource();
        List<CancellationToken> tokens = [];
        using var reader = new FakeReader(new FakeSet("id", [1])) { OnRead = tokens.Add };
        using var command = new FakeCommand(reader) { OnExecution = tokens.Add };

        Assert.Equal(
            FakeCommand.Changed,
            await DriverCallCancellation.ExecuteNonQueryAsync(command, caller.Token)
        );
        Assert.Equal(
            FakeCommand.Scalar,
            await DriverCallCancellation.ExecuteScalarAsync(command, caller.Token)
        );

        Assert.Equal(Enumerable.Repeat(caller.Token, 2), tokens);
    }

    [Theory]
    [MemberData(nameof(CallNames))]
    public async Task CommandOrReader_ThatIsNull_IsRefused(string call) =>
        await Assert.ThrowsAsync<ArgumentNullException>(
            call == "ReadAsync" ? "reader" : "command",
            () => Calls[call](null!, null!, Cancelled)
        );

    // What the method throws when its driver call cancels the caller and then fails.
    private static async Task<Exception?> FailAsync(
        string call,
        Exception failure,
        bool inItsTask,
        CancellationTokenSource? cancelled = null
    )
    {
        using var own = new CancellationTokenSource();
        var caller = cancelled ?? own;
        using var reader = new FakeReader
        {
            ReadFailure = failure,
            ReadFailsInItsTask = inItsTask,
            OnRead = _ => caller.Cancel(),
        };
        using var command = new FakeCommand(reader)
        {
            ExecutionFailure = failure,
            FailsInItsTask = inItsTask,
            OnExecution = _ => caller.Cancel(),
        };

        return await Record.ExceptionAsync(() => Calls[call](command, reader, caller.Token));
    }

    private static CancellationToken OtherToken()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        return source.Token;
    }
}
