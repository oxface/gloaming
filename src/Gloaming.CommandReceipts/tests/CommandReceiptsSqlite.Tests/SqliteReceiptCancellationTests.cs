using System.Data.Common;
using Gloaming.CommandReceipts.Behaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Gloaming.CommandReceipts.Sqlite.Tests;

// The shared cancellations, and those that only Microsoft.Data.Sqlite has: it steps through the rows
// itself, and refuses a cancelled token with a cancellation that doesn't carry it.
public sealed class SqliteReceiptCancellationTests : ReceiptCancellationBehaviour
{
    private readonly SqliteHarness _harness;

    public SqliteReceiptCancellationTests()
        : this(new SqliteHarness(deferred: true)) { }

    private SqliteReceiptCancellationTests(SqliteHarness harness)
        : base(harness) => _harness = harness;

    // A verification reads the stored definitions after its BEGIN and its temporary table.
    [Fact]
    public async Task Verification_CancelledAsItsSecondRowFails_ThrowsTheCallersCancellation()
    {
        await using var connection = await FailingAsync();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        connection.FailAt(3, caller, afterFirstRow: true);

        var cancelled = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            _harness.VerifyTableAsync(connection, caller.Token)
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.True(FailingSqliteConnection.Caused(cancelled.InnerException));
    }

    // A lock timeout is a SqliteException too, and a caller who did not cancel must see it.
    [Fact]
    public async Task Verification_FailingAtItsSecondRowWithoutCancellation_ThrowsTheDriversException()
    {
        await using var connection = await FailingAsync();
        connection.FailAt(3, caller: null, afterFirstRow: true);

        var failure = await Assert.ThrowsAsync<SqliteException>(() =>
            _harness.VerifyTableAsync(connection, Token)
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
    ) => SqliteLockWait.CancelOnceItWaitsAsync((SqliteConnection)waiter, operation, caller);

    // A write takes the lock of the whole database.
    protected override string LockTableSql => "UPDATE effects SET id = id WHERE 0";

    private async Task<FailingSqliteConnection> FailingAsync()
    {
        var connection = new FailingSqliteConnection(_harness.ConnectionString());
        await connection.OpenAsync(Token);
        return connection;
    }
}
