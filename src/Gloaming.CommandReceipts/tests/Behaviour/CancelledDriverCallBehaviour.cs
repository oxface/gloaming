using System.Data.Common;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.CommandReceipts.Behaviour;

/// <summary>A driver reports a command cancelled on the server in several ways, and the moment
/// decides which. A connection without a server reports each of them, at each call with which a store
/// reads or writes a receipt.</summary>
/// <param name="receipts">The database's store. Nothing opens a database.</param>
/// <param name="driver">The database's driver.</param>
public abstract class CancelledDriverCallBehaviour(
    CommandReceiptStore receipts,
    CancelledDriver driver
)
{
    /// <summary>The steps of a store call after its lock, each of which is one driver call.</summary>
    public static TheoryData<string> Steps { get; } =
        new("the read", "the read's row", "the read's disposal", "the insert");

    /// <summary>Each step with each report.</summary>
    public static TheoryData<string, string> CancelledSteps
    {
        get
        {
            var cancelled = new TheoryData<string, string>();
            foreach (string report in CancelledDriver.Reports)
            foreach (string step in Steps.Select(row => row.Data))
                cancelled.Add(step, report);

            return cancelled;
        }
    }

    [Theory]
    [MemberData(nameof(CancelledSteps))]
    public Task Operation_CancelledDuringADriverCall_ThrowsTheCallersCancellation(
        string step,
        string report
    ) =>
        CancelledReceiptCall.AssertCancellationAsync(
            driver,
            Call(step),
            report,
            (transaction, caller) => RunAsync(transaction, step, caller)
        );

    [Theory]
    [MemberData(nameof(Steps))]
    public Task Operation_FailingAtADriverCallWithoutCancellation_ThrowsTheDriversException(
        string step
    ) =>
        CancelledReceiptCall.AssertFailureAsync(driver, Call(step), (transaction, token) =>
            RunAsync(transaction, step, token)
        );

    private static DriverCall Call(string step) =>
        step switch
        {
            "the read" => DriverCall.Reader,
            "the read's row" => DriverCall.Read,
            "the read's disposal" => DriverCall.Close,
            _ => DriverCall.NonQuery,
        };

    private Task RunAsync(DbTransaction transaction, string step, CancellationToken token) =>
        step == "the insert"
            ? receipts.RetainAsync(
                transaction,
                CancelledReceiptCall.Key,
                "input",
                new(1, "result"),
                token
            )
            : receipts.AcquireAsync(transaction, CancelledReceiptCall.Key, "input", token);
}
