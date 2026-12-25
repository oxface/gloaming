using System.Data.Common;

namespace Gloaming.Messaging;

// A caller who cancelled receives an OperationCanceledException, also where a driver, or EF around
// it, reported the cancelled statement as another exception. The steps run in here can include
// consumer code, so only a DbException in the chain counts: any other failure stays what it is.
internal static class DatabaseCancellation
{
    internal static async Task RunAsync(
        Func<CancellationToken, Task> step,
        CancellationToken cancellationToken
    ) =>
        await RunAsync(
            async token =>
            {
                await step(token);
                return true;
            },
            cancellationToken
        );

    internal static async Task<T> RunAsync<T>(
        Func<CancellationToken, Task<T>> step,
        CancellationToken cancellationToken
    )
    {
        try
        {
            return await step(cancellationToken);
        }
        catch (Exception failure)
            when (cancellationToken.IsCancellationRequested
                && failure is not OperationCanceledException
                && HasDatabaseFailure(failure)
            )
        {
            throw new OperationCanceledException(
                "The caller cancelled the operation.",
                failure,
                cancellationToken
            );
        }
    }

    private static bool HasDatabaseFailure(Exception? failure)
    {
        for (; failure is not null; failure = failure.InnerException)
            if (failure is DbException)
                return true;

        return false;
    }
}
