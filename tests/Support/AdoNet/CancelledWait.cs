using System.Diagnostics;

namespace Gloaming.Tests.Infrastructure;

// Cancels a caller whose call is waiting, and requires the call to end soon after. Without that
// limit a case also passes with a call that never got the token: a timeout of the driver ends the
// wait too, and a package reports what the driver then throws as the caller's cancellation.
public static class CancelledWait
{
    // Below the drivers' default timeouts, 15 seconds to connect and 30 for a command, and far
    // above what a cancellation takes on a loaded machine.
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    // Ends as the call does, unless the call ran past the limit.
    public static async Task CancelAsync(Task waiting, CancellationTokenSource caller)
    {
        var sinceCancelled = Stopwatch.StartNew();
        await caller.CancelAsync();
        try
        {
            await waiting;
        }
        finally
        {
            RequireWithinLimit(sinceCancelled.Elapsed);
        }
    }

    private static void RequireWithinLimit(TimeSpan elapsed)
    {
        if (elapsed > Limit)
            throw new TimeoutException(
                $"The call ran {elapsed.TotalSeconds:F1} s after the caller cancelled it, "
                    + "so the cancellation did not end its wait."
            );
    }
}
