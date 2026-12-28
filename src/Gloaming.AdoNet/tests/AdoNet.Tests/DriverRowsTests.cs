using System.Data.Common;
using Gloaming.AdoNet.StorageAuthoring;

namespace Gloaming.AdoNet.Tests;

public sealed class DriverRowsTests
{
    private const string Own = "own_id";

    private static readonly CancellationToken Cancelled = new(canceled: true);

    // Each of the three reads, whose execution, reads and disposal are the same.
    private static readonly Func<DbCommand, CancellationToken, Task>[] Reads =
    [
        (command, token) => DriverRows.ReadAsync(command, Number, token),
        (command, token) => DriverRows.ReadSetsAsync(command, Number, Number, token),
        (command, token) => DriverRows.ReadLastSetAsync(command, Own, token),
    ];

    public static TheoryData<int> EachRead => new(0, 1, 2);

    [Fact]
    public async Task Rows_OfOneSet_AreReadInTheirOrder()
    {
        using var reader = new FakeReader(new FakeSet(Own, [3], [1], [2]));

        var rows = await ReadAsync(reader, Number);

        Assert.Equal([3, 1, 2], rows);
        Assert.True(reader.IsDisposed);
    }

    [Fact]
    public async Task Rows_OfACommandWithoutAny_AreAnEmptyList()
    {
        using var reader = new FakeReader(new FakeSet(Own));

        Assert.Empty(await ReadAsync(reader, Number));
    }

    [Fact]
    public async Task Rows_OfTwoSets_AreKeptApart()
    {
        using var reader = new FakeReader(new FakeSet(Own, [1], [2]), new FakeSet("name", ["a"]));
        using var command = new FakeCommand(reader);

        var rows = await DriverRows.ReadSetsAsync(
            command,
            Number,
            row => row.GetString(0),
            TestContext.Current.CancellationToken
        );

        Assert.Equal([1, 2], rows.First);
        Assert.Equal(["a"], rows.Second);
    }

    [Fact]
    public async Task SecondSet_ThatTheCommandDidNotReturn_IsEmpty()
    {
        using var reader = new FakeReader(new FakeSet(Own, [1]));
        using var command = new FakeCommand(reader);

        var rows = await DriverRows.ReadSetsAsync(
            command,
            Number,
            Number,
            TestContext.Current.CancellationToken
        );

        Assert.Equal([1], rows.First);
        Assert.Empty(rows.Second);
    }

    // The caller's own refusal in a row function must not turn into a cancellation.
    [Fact]
    public async Task RowFunctionsFailure_AfterTheCallerCancelled_IsThrownUnchanged()
    {
        var failure = new InvalidOperationException("the row is not valid");
        using var reader = new FakeReader(new FakeSet(Own, [1]));
        using var command = new FakeCommand(reader);

        var thrown = await Record.ExceptionAsync(() =>
            DriverRows.ReadAsync<int>(command, _ => throw failure, Cancelled)
        );

        Assert.Same(failure, thrown);
        Assert.True(reader.IsDisposed);
    }

    [Theory]
    [MemberData(nameof(EachRead))]
    public async Task ExecutionsFailure_BeforeItsTask_BecomesTheCallersCancellation(int read)
    {
        var failure = new DatabaseFailure();
        using var reader = new FakeReader();
        using var command = new FakeCommand(reader) { ExecutionFailure = failure };

        await AssertCancelledAsync(failure, () => Reads[read](command, Cancelled));
    }

    // The execution, the reads of a row and of the end, and the step to the next set.
    [Theory]
    [InlineData(0, 3)]
    [InlineData(1, 4)]
    [InlineData(2, 4)]
    public async Task DriverCalls_OfOneRead_ReceiveTheCallersToken(int read, int calls)
    {
        using var caller = new CancellationTokenSource();
        List<CancellationToken> tokens = [];
        using var reader = new FakeReader(new FakeSet(Own, [1])) { OnRead = tokens.Add };
        using var command = new FakeCommand(reader) { OnExecution = tokens.Add };

        await Reads[read](command, caller.Token);

        Assert.Equal(Enumerable.Repeat(caller.Token, calls), tokens);
    }

    [Theory]
    [MemberData(nameof(EachRead))]
    public async Task ReadsFailure_AfterTheCallerCancelled_BecomesTheCallersCancellation(int read)
    {
        var failure = new DatabaseFailure();
        using var reader = new FakeReader(new FakeSet(Own, [1]))
        {
            FailureAtTheEndOfARowRead = failure,
        };
        using var command = new FakeCommand(reader);

        await AssertCancelledAsync(failure, () => Reads[read](command, Cancelled));
        Assert.True(reader.IsDisposed);
    }

    [Theory]
    [MemberData(nameof(EachRead))]
    public async Task DisposalsFailure_AfterAFailedRead_LeavesTheReadsFailure(int read)
    {
        var failure = new DatabaseFailure();
        using var reader = new FakeReader(new FakeSet(Own, [1]))
        {
            FailureAtTheEndOfARowRead = failure,
            DisposalFailure = new InvalidOperationException("the disposal's"),
        };
        using var command = new FakeCommand(reader);

        var thrown = await Record.ExceptionAsync(() =>
            Reads[read](command, TestContext.Current.CancellationToken)
        );

        Assert.Same(failure, thrown);
        Assert.True(reader.IsDisposed);
    }

    // The disposal receives what the database sends after the last row, such as an error.
    [Theory]
    [MemberData(nameof(EachRead))]
    public async Task DisposalsFailure_AfterEveryRowWasRead_IsThrown(int read)
    {
        var failure = new DatabaseFailure();
        using var reader = new FakeReader(new FakeSet(Own, [1])) { DisposalFailure = failure };
        using var command = new FakeCommand(reader);

        var thrown = await Record.ExceptionAsync(() =>
            Reads[read](command, TestContext.Current.CancellationToken)
        );

        Assert.Same(failure, thrown);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisposalsFailure_WhenTheCallerCancelledMeanwhile_BecomesTheCallersCancellation(
        bool inItsTask
    )
    {
        using var caller = new CancellationTokenSource();
        var failure = new DatabaseFailure();
        using var reader = new FakeReader(new FakeSet(Own, [1]))
        {
            DisposalFailure = failure,
            DisposalFailsInItsTask = inItsTask,
            OnDisposal = caller.Cancel,
        };
        using var command = new FakeCommand(reader);

        var thrown = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            DriverRows.ReadAsync(command, Number, caller.Token)
        );

        Assert.Equal(caller.Token, thrown.CancellationToken);
        Assert.Same(failure, thrown.InnerException);
    }

    // The first set of a trigger holds a type that the client can't read, and the second has the name of
    // the command's own.
    [Fact]
    public async Task LastSet_AfterSetsOfATrigger_IsTheOnlyOneReturned()
    {
        using var reader = new FakeReader(
            new FakeSet("shape", [new NotSupportedException("unreadable")]),
            new FakeSet(Own, ["a trigger's"]),
            new FakeSet(Own, [1, "a"], [2, DBNull.Value])
        );
        using var command = new FakeCommand(reader);

        var rows = await DriverRows.ReadLastSetAsync(
            command,
            Own,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(
            [
                [1, "a"],
                [2, DBNull.Value],
            ],
            rows
        );
        Assert.Equal(4, reader.RowsRead);
    }

    [Fact]
    public async Task LastSet_WithoutRows_IsAnEmptyList()
    {
        using var reader = new FakeReader(new FakeSet(Own));
        using var command = new FakeCommand(reader);

        Assert.Empty(
            await DriverRows.ReadLastSetAsync(command, Own, TestContext.Current.CancellationToken)
        );
    }

    // A trigger's set after a set that has the name leaves the command without an answer of its own.
    [Fact]
    public async Task LastSet_WithAnotherFirstColumn_IsRefusedByTheNameOfTheMissingOne()
    {
        using var reader = new FakeReader(
            new FakeSet(Own, [1]),
            new FakeSet(Own.ToUpperInvariant(), [2])
        );

        await AssertNoAnswerAsync(reader);
    }

    [Fact]
    public async Task LastSet_OfACommandWithoutAny_IsRefusedByTheNameOfTheMissingOne()
    {
        using var reader = new FakeReader();

        await AssertNoAnswerAsync(reader);
    }

    // A trigger can raise an error after its sets, which arrives where the next set would.
    [Fact]
    public async Task LastSet_WhenTheCommandFailsAfterIt_IsNotReturned()
    {
        var failure = new DatabaseFailure();
        using var reader = new FakeReader(new FakeSet(Own, [1]))
        {
            FailureAtTheEndOfTheSets = failure,
        };
        using var command = new FakeCommand(reader);

        var thrown = await Record.ExceptionAsync(() =>
            DriverRows.ReadLastSetAsync(command, Own, TestContext.Current.CancellationToken)
        );

        Assert.Same(failure, thrown);
    }

    private static int Number(DbDataReader row) => row.GetInt32(0);

    private static async Task<IReadOnlyList<TRow>> ReadAsync<TRow>(
        FakeReader reader,
        Func<DbDataReader, TRow> row
    )
    {
        using var command = new FakeCommand(reader);
        return await DriverRows.ReadAsync(command, row, TestContext.Current.CancellationToken);
    }

    private static async Task AssertCancelledAsync(Exception failure, Func<Task> read)
    {
        var thrown = await Assert.ThrowsAsync<OperationCanceledException>(read);

        Assert.Equal(Cancelled, thrown.CancellationToken);
        Assert.Same(failure, thrown.InnerException);
    }

    private static async Task AssertNoAnswerAsync(FakeReader reader)
    {
        using var command = new FakeCommand(reader);

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DriverRows.ReadLastSetAsync(command, Own, TestContext.Current.CancellationToken)
        );

        Assert.Contains(Own, refusal.Message, StringComparison.Ordinal);
        Assert.True(reader.IsDisposed);
    }
}
