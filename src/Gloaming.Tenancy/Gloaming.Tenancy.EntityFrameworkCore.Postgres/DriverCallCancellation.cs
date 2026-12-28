using System.Data.Common;

namespace Gloaming.Tenancy.EntityFrameworkCore.Postgres;

// For exactly one call to a driver. A caller who cancelled receives an OperationCanceledException
// with its own token, whatever the driver threw: SqlClient reports the cancelled command as a
// DbException, as an InvalidOperationException or as a cancellation without the token, depending on
// the moment. Consumer code and the package itself throw an InvalidOperationException for reasons
// of their own.
internal static class DriverCallCancellation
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
                && (
                    failure is DbException or InvalidOperationException
                    || failure is OperationCanceledException cancelled
                        && cancelled.CancellationToken != cancellationToken
                )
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
