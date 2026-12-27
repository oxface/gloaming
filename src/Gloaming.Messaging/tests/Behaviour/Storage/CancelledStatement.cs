using System.Data.Common;

namespace Gloaming.Messaging.StorageBehaviour;

// How a cancelled statement can come out of consumer code: as the driver threw it, or inside the
// exceptions EF puts around it.
public static class CancelledStatement
{
    public static TheoryData<string> Shapes { get; } =
        new("driver", "save", "query", "another token");

    public static Exception Create(string shape) =>
        shape switch
        {
            "driver" => new DriverException(),
            "save" => new IOException("The save failed.", new DriverException()),
            "query" => new InvalidOperationException(
                "Consider enabling transient error resiliency.",
                new IOException("The save failed.", new DriverException())
            ),
            "another token" => new OperationCanceledException(
                new CancellationToken(canceled: true)
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(shape)),
        };

    private sealed class DriverException() : DbException("Operation cancelled by user.");
}
