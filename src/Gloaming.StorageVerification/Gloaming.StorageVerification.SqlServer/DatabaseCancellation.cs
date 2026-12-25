using System.Data.Common;

namespace Gloaming.StorageVerification.SqlServer;

// A caller who cancelled receives an OperationCanceledException with its own token, whatever the
// driver threw. SqlClient reports a command cancelled on the server as a SqlException, as an
// InvalidOperationException or as a cancellation without the token, depending on the moment. Only
// a driver's call belongs in here: the package's own refusals are InvalidOperationExceptions too.
internal static class DatabaseCancellation
{
    internal static async Task<T> RunAsync<T>(
        Func<CancellationToken, Task<T>> driverCall,
        CancellationToken cancellationToken
    )
    {
        try
        {
            return await driverCall(cancellationToken);
        }
        catch (Exception failure)
            when (cancellationToken.IsCancellationRequested
                && failure switch
                {
                    OperationCanceledException cancelled => cancelled.CancellationToken
                        != cancellationToken,
                    DbException or InvalidOperationException => true,
                    _ => false,
                }
            )
        {
            throw new OperationCanceledException(
                "The caller cancelled the operation.",
                failure,
                cancellationToken
            );
        }
    }
}
