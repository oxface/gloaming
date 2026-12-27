using System.Data.Common;

namespace Gloaming.Tests.Infrastructure;

// One driver's part of CancelledConnection, and what it can throw for a command that was cancelled on
// the server. The moment decides which, so a test on a server sees only one of them.
public abstract class CancelledDriver
{
    public static IReadOnlyList<string> Reports { get; } =
    ["cancelled command", "failed command", "InvalidOperationException", "no token"];

    // An unconnected command of the driver, which holds the parameters.
    public abstract DbCommand CreateCommand();

    // What a scalar query of the library answers when it found nothing to refuse.
    public abstract object? Scalar { get; }

    // The database's error for a command it cancelled.
    protected abstract DbException CancelledCommand();

    // An error with another code, with which the database can answer a cancellation too.
    protected abstract DbException FailedCommand();

    public Exception Create(string report) =>
        report switch
        {
            "cancelled command" => CancelledCommand(),
            "failed command" => FailedCommand(),
            "InvalidOperationException" => new InvalidOperationException("The command ended."),
            // A cancellation that does not say whose it is.
            "no token" => new TaskCanceledException(),
            _ => throw new ArgumentOutOfRangeException(nameof(report)),
        };
}
