using System.Data.Common;

namespace Gloaming.Agents.Workflows.EntityFrameworkCore;

// A caller who cancelled receives an OperationCanceledException with its own token, also where the
// driver, or EF around it, reported the cancelled statement as a DbException. So does one whose
// driver or consumer code threw a cancellation with another token. A call can include consumer
// code, so every other failure stays what it is.
internal static class DatabaseCancellation
{
    internal static async Task<T> RunAsync<T>(
        Func<CancellationToken, Task<T>> call,
        CancellationToken cancellationToken
    )
    {
        try
        {
            return await call(cancellationToken);
        }
        catch (Exception failure)
            when (cancellationToken.IsCancellationRequested
                && ReportsCancellation(failure, cancellationToken)
            )
        {
            throw new OperationCanceledException(
                "The caller cancelled the operation.",
                failure,
                cancellationToken
            );
        }
    }

    private static bool ReportsCancellation(Exception failure, CancellationToken cancellationToken)
    {
        if (failure is OperationCanceledException cancelled)
            return cancelled.CancellationToken != cancellationToken;

        for (Exception? cause = failure; cause is not null; cause = cause.InnerException)
            if (cause is DbException)
                return true;

        return false;
    }
}
