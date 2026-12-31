using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.StorageBehaviour;

// What an operation throws when a driver call it makes ends with a failure, on a connection without a
// server.
public static class CancelledDriverCall
{
    // The storage operations that CancelledDriverCallBehaviour runs.
    public static TheoryData<string> Operations { get; } =
        new(
            "dispatch",
            "process",
            "enqueue",
            "receive",
            "list",
            "get inbox",
            "get outbox",
            "discard inbox",
            "discard outbox",
            "backlog",
            "inbox backlog",
            "read workflow",
            "verify"
        );

    // Each of them with each report of the driver.
    public static TheoryData<string, string> Cancellations
    {
        get
        {
            var cancelled = new TheoryData<string, string>();
            foreach (string report in CancelledDriver.Reports)
            foreach (string operation in Operations.Select(row => row.Data))
                cancelled.Add(operation, report);

            return cancelled;
        }
    }

    // The caller cancelled during the call: the caller's cancellation, with what the driver reported
    // inside.
    public static async Task AssertCancellationAsync(
        CancelledDriver driver,
        DriverCall at,
        string report,
        Func<CancelledConnection, CancellationToken, Task> operation
    )
    {
        var failure = driver.Create(report);
        using var caller = new CancellationTokenSource();
        await using var connection = new CancelledConnection(caller, at, failure, driver);

        var thrown = await Record.ExceptionAsync(() => operation(connection, caller.Token));

        Assert.True(thrown?.GetType() == typeof(OperationCanceledException), $"{at}: {thrown}");
        Assert.Equal(caller.Token, ((OperationCanceledException)thrown).CancellationToken);
        Assert.Same(failure, thrown.InnerException);
    }

    // Nobody cancelled. A lock timeout or a missing right is a DbException too, and the caller must
    // see it.
    public static async Task AssertFailureAsync(
        CancelledDriver driver,
        DriverCall at,
        Func<CancelledConnection, CancellationToken, Task> operation
    )
    {
        var failure = driver.Create("failed command");
        await using var connection = new CancelledConnection(caller: null, at, failure, driver);

        var thrown = await Record.ExceptionAsync(() =>
            operation(connection, TestContext.Current.CancellationToken)
        );

        Assert.True(ReferenceEquals(failure, thrown), $"{at}: {thrown}");
    }
}
