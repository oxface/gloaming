namespace Gloaming.Messaging.EntityFrameworkCore.Hosting;

// Validated polling delays for a sequential worker. Both are positive and fit native
// Task.Delay bounds, so the loop never spins and never waits beyond what Task.Delay accepts.
internal sealed class PollingDelays
{
    private PollingDelays(TimeSpan idle, TimeSpan failure)
    {
        Idle = idle;
        Failure = failure;
    }

    internal TimeSpan Idle { get; }

    internal TimeSpan Failure { get; }

    // Throws ArgumentOutOfRangeException for the public options argument named by paramName.
    internal static PollingDelays Create(TimeSpan idle, TimeSpan failure, string paramName) =>
        Fits(idle) && Fits(failure)
            ? new(idle, failure)
            : throw new ArgumentOutOfRangeException(paramName);

    private static bool Fits(TimeSpan delay) =>
        delay > TimeSpan.Zero && delay.TotalMilliseconds <= int.MaxValue;
}
