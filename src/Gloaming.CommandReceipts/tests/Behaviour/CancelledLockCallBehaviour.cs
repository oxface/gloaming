using System.Data.Common;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.CommandReceipts.Behaviour;

/// <summary>The driver call with which a server's store takes the key's lock, for each way in which
/// its driver reports a cancelled command. SQLite's driver can't cancel a running statement;
/// <see cref="CancelledStatementBehaviour"/> covers how its lock statement fails.</summary>
/// <param name="receipts">The database's store. Nothing opens a database.</param>
/// <param name="driver">The database's driver.</param>
/// <param name="lockCall">How the store takes the key's lock.</param>
public abstract class CancelledLockCallBehaviour(
    CommandReceiptStore receipts,
    CancelledDriver driver,
    DriverCall lockCall
)
{
    /// <summary>What the driver can report.</summary>
    public static TheoryData<string> Reports { get; } = new(CancelledDriver.Reports);

    [Theory]
    [MemberData(nameof(Reports))]
    public Task Acquire_CancelledAsItTakesTheLock_ThrowsTheCallersCancellation(string report) =>
        CancelledReceiptCall.AssertCancellationAsync(driver, lockCall, report, AcquireAsync);

    [Fact]
    public Task Acquire_FailingToTakeTheLockWithoutCancellation_ThrowsTheDriversException() =>
        CancelledReceiptCall.AssertFailureAsync(driver, lockCall, AcquireAsync);

    private Task AcquireAsync(DbTransaction transaction, CancellationToken caller) =>
        receipts.AcquireAsync(transaction, CancelledReceiptCall.Key, "input", caller);
}
