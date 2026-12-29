using System.Data.Common;
using Gloaming.AdoNet.StorageAuthoring;

namespace Gloaming.AdoNet.Tests;

public sealed class DatabaseCancellationTests
{
    private static readonly CancellationToken Cancelled = new(canceled: true);

    public static TheoryData<Exception> DatabaseFailures =>
        [
            new DatabaseFailure(),
            new InvalidOperationException("wrapped", new DatabaseFailure()),
            new ArgumentException("wrapped twice", new IOException("", new DatabaseFailure())),
            new OperationCanceledException(),
            new OperationCanceledException(OtherToken()),
            new TaskCanceledException("wrapped", new DatabaseFailure()),
        ];

    public static TheoryData<Exception> OtherFailures =>
        [
            new InvalidOperationException("the consumer's own"),
            new ArgumentException("refused"),
            new OperationCanceledException("the caller's", new DatabaseFailure(), Cancelled),
        ];

    [Theory]
    [MemberData(nameof(DatabaseFailures))]
    public async Task DatabaseFailure_AfterTheCallerCancelled_BecomesTheCallersCancellation(
        Exception failure
    )
    {
        var thrown = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            DatabaseCancellation.AwaitAndTranslateAsync(Task.FromException(failure), Cancelled)
        );

        Assert.Equal(Cancelled, thrown.CancellationToken);
        Assert.Same(failure, thrown.InnerException);
    }

    [Theory]
    [MemberData(nameof(OtherFailures))]
    public async Task OtherFailure_AfterTheCallerCancelled_IsThrownUnchanged(Exception failure)
    {
        var thrown = await Record.ExceptionAsync(() =>
            DatabaseCancellation.AwaitAndTranslateAsync(Task.FromException(failure), Cancelled)
        );

        Assert.Same(failure, thrown);
    }

    [Theory]
    [MemberData(nameof(DatabaseFailures))]
    public async Task DatabaseFailure_WithoutACancellation_IsThrownUnchanged(Exception failure)
    {
        using var caller = new CancellationTokenSource();

        var thrown = await Record.ExceptionAsync(() =>
            DatabaseCancellation.AwaitAndTranslateAsync(Task.FromException(failure), caller.Token)
        );

        Assert.Same(failure, thrown);
    }

    [Fact]
    public async Task WorkWithAResult_AfterTheCallerCancelled_ReportsAFailureAlike()
    {
        var failure = new DatabaseFailure();

        var thrown = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            DatabaseCancellation.AwaitAndTranslateAsync(Task.FromException<int>(failure), Cancelled)
        );

        Assert.Equal(Cancelled, thrown.CancellationToken);
        Assert.Same(failure, thrown.InnerException);
    }

    [Fact]
    public async Task CompletedWork_AfterALateCancellation_KeepsItsResult()
    {
        await DatabaseCancellation.AwaitAndTranslateAsync(Task.CompletedTask, Cancelled);

        Assert.Equal(
            7,
            await DatabaseCancellation.AwaitAndTranslateAsync(Task.FromResult(7), Cancelled)
        );
    }

    // The caller starts the work, so what it throws before its task never reaches the helper.
    [Fact]
    public async Task Failure_BeforeTheWorkReturnedItsTask_IsThrownUnchanged()
    {
        var failure = new DatabaseFailure();

        var thrown = await Record.ExceptionAsync(() =>
            DatabaseCancellation.AwaitAndTranslateAsync(Start(), Cancelled)
        );

        Assert.Same(failure, thrown);

        Task Start() => throw failure;
    }

    [Fact]
    public async Task Work_ThatIsNull_IsRefused()
    {
        await Assert.ThrowsAsync<ArgumentNullException>("work", () =>
            DatabaseCancellation.AwaitAndTranslateAsync(null!, Cancelled)
        );
        await Assert.ThrowsAsync<ArgumentNullException>("work", () =>
            DatabaseCancellation.AwaitAndTranslateAsync<int>(null!, Cancelled)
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
            (command, reader, token) => DatabaseCancellation.ExecuteNonQueryAsync(command, token)
        },
        {
            "ExecuteScalarAsync",
            (command, reader, token) => DatabaseCancellation.ExecuteScalarAsync(command, token)
        },
        {
            "ExecuteReaderAsync",
            (command, reader, token) => DatabaseCancellation.ExecuteReaderAsync(command, token)
        },
        { "ReadAsync", (command, reader, token) => DatabaseCancellation.ReadAsync(reader, token) },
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
    public async Task InvalidOperation_OfADriverCallAfterTheCallerCancelled_IsThrownUnchanged(
        string call
    )
    {
        var failure = new InvalidOperationException("the connection is closed");

        Assert.Same(failure, await FailAsync(call, failure, inItsTask: true));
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
            await DatabaseCancellation.ExecuteNonQueryAsync(command, caller.Token)
        );
        Assert.Equal(
            FakeCommand.Scalar,
            await DatabaseCancellation.ExecuteScalarAsync(command, caller.Token)
        );
        Assert.True(await DatabaseCancellation.ReadAsync(reader, caller.Token));
        Assert.Same(reader, await DatabaseCancellation.ExecuteReaderAsync(command, caller.Token));

        Assert.Equal(Enumerable.Repeat(caller.Token, 4), tokens);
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
