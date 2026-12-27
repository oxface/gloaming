using System.Data.Common;
using Gloaming.CommandReceipts.Behaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Gloaming.CommandReceipts.Sqlite.Tests;

// The shared cancellations, and each statement of a store call by itself.
public sealed class SqliteReceiptCancellationTests : ReceiptCancellationBehaviour
{
    private readonly SqliteHarness _harness;

    public SqliteReceiptCancellationTests()
        : this(new SqliteHarness(deferred: true)) { }

    private SqliteReceiptCancellationTests(SqliteHarness harness)
        : base(harness) => _harness = harness;

    // An acquisition's lock and read, a retention's insert, and a verification's read of the stored
    // definitions, which follows its BEGIN and its temporary table. The last value: whether the
    // statement fails after its first row instead of its execution.
    public static TheoryData<string, int, bool> Statements =>
        new()
        {
            { "acquire", 1, false },
            { "acquire", 2, false },
            { "retain", 1, false },
            { "verify", 3, false },
            { "verify", 3, true },
        };

    [Theory]
    [MemberData(nameof(Statements))]
    public async Task Operation_CancelledAsAStatementFails_ThrowsTheCallersCancellation(
        string operation,
        int statement,
        bool afterFirstRow
    )
    {
        await using var connection = await FailingAsync();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            FailAtAsync(connection, operation, statement, afterFirstRow, caller)
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.True(FailingSqliteConnection.Caused(cancelled.InnerException));
    }

    // A lock timeout is a SqliteException too, and a caller who did not cancel must see it.
    [Theory]
    [MemberData(nameof(Statements))]
    public async Task Operation_FailingAtAStatementWithoutCancellation_ThrowsTheDriversException(
        string operation,
        int statement,
        bool afterFirstRow
    )
    {
        await using var connection = await FailingAsync();

        var failure = await Assert.ThrowsAsync<SqliteException>(() =>
            FailAtAsync(connection, operation, statement, afterFirstRow, caller: null)
        );

        Assert.True(FailingSqliteConnection.Caused(failure));
    }

    // The statement that takes the lock succeeds, and the driver refuses the token at the read with
    // a cancellation that doesn't carry it.
    [Fact]
    public async Task Acquire_CancelledBetweenItsLockAndItsRead_ThrowsTheCallersCancellation()
    {
        await using var connection = await FailingAsync();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await using var transaction = await _harness.BeginAsync(connection, Token);
        connection.CancelDuring(1, caller);

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RunAsync(transaction, "acquire", caller.Token)
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
    }

    protected override Task CancelOnceItWaitsAsync(
        DbConnection waiter,
        Func<Task> operation,
        CancellationTokenSource caller
    ) => SqliteLockWait.CancelOnceItRetriesAsync((SqliteConnection)waiter, operation, caller);

    // A write takes the lock of the whole database.
    protected override string LockTableSql => "UPDATE effects SET id = id WHERE 0";

    private async Task<FailingSqliteConnection> FailingAsync()
    {
        var connection = new FailingSqliteConnection(_harness.ConnectionString());
        await connection.OpenAsync(Token);
        return connection;
    }

    private async Task FailAtAsync(
        FailingSqliteConnection connection,
        string operation,
        int statement,
        bool afterFirstRow,
        CancellationTokenSource? caller
    )
    {
        if (operation == "verify")
        {
            connection.FailAt(statement, caller, afterFirstRow);
            await _harness.VerifyTableAsync(connection, caller?.Token ?? Token);
            return;
        }

        await using var transaction = await _harness.BeginAsync(connection, Token);
        connection.FailAt(statement, caller, afterFirstRow);
        await RunAsync(transaction, operation, caller?.Token ?? Token);
    }
}
