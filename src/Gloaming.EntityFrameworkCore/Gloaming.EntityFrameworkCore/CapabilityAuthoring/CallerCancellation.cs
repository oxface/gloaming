using System.Data.Common;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.EntityFrameworkCore.CapabilityAuthoring;

/// <summary>
/// The caller's cancellation of an EF call, for a capability that reports it alike on every database.
/// </summary>
/// <remarks>
/// A driver, or EF around it, can report a statement that the caller cancelled as a failure. SqlClient
/// does so for a statement that waits on the server, and the moment decides which exception it throws.
/// </remarks>
public static class CallerCancellation
{
    /// <summary>Awaits an EF call, and throws <see cref="OperationCanceledException"/> with the caller's
    /// token when the call failed after the caller cancelled.</summary>
    /// <remarks>
    /// When the token is cancelled and the call threw, these exceptions are translated:
    /// <list type="bullet">
    /// <item><description>an exception that is a <see cref="DbException"/> or has one in its chain of
    /// inner exceptions;</description></item>
    /// <item><description>a <see cref="DbUpdateException"/>;</description></item>
    /// <item><description>an <see cref="InvalidOperationException"/>;</description></item>
    /// <item><description>an <see cref="OperationCanceledException"/> that does not carry the caller's
    /// token.</description></item>
    /// </list>
    /// Everything else is thrown unchanged: an <see cref="OperationCanceledException"/> that carries the
    /// caller's token, an exception of another type such as <see cref="ArgumentException"/>, and every
    /// failure while the token is not cancelled. A cancellation that arrives after the call completed
    /// changes nothing, and the result is returned.
    /// <para>
    /// The exception does not tell why the call failed. A database error that has another cause, such
    /// as a unique violation, is translated too when the token is cancelled by then. A save also runs
    /// the save guards and the consumer's interceptors: when one of them refuses with
    /// <see cref="InvalidOperationException"/> and the token is cancelled, the caller receives the
    /// cancellation with the refusal as the inner exception. The exception does not tell whether the
    /// save took effect: outside a transaction, EF can have committed it before the failure.
    /// </para>
    /// <para>
    /// Pass one EF call and keep the capability's own refusals, which are
    /// <see cref="InvalidOperationException"/>s as well, outside it. An exception that is thrown before
    /// the call has returned its task is not seen here.
    /// </para>
    /// </remarks>
    /// <typeparam name="T">What the call returns.</typeparam>
    /// <param name="databaseCall">The call, started with <paramref name="cancellationToken"/>.</param>
    /// <param name="cancellationToken">The caller's token, the same one that the call was started
    /// with.</param>
    /// <returns>The call's result.</returns>
    /// <exception cref="OperationCanceledException">The caller cancelled before the call completed. When
    /// the call reported that as another exception, that one is the inner exception.</exception>
    public static async Task<T> AwaitAndTranslateAsync<T>(
        Task<T> databaseCall,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(databaseCall);

        try
        {
            return await databaseCall;
        }
        catch (Exception failure)
            when (cancellationToken.IsCancellationRequested
                && CanReportACancellation(failure, cancellationToken)
            )
        {
            throw new OperationCanceledException(
                "The caller cancelled the operation.",
                failure,
                cancellationToken
            );
        }
    }

    private static bool CanReportACancellation(
        Exception failure,
        CancellationToken cancellationToken
    ) =>
        failure switch
        {
            OperationCanceledException cancelled => cancelled.CancellationToken
                != cancellationToken,
            DbUpdateException or InvalidOperationException => true,
            _ => HasDatabaseFailure(failure),
        };

    private static bool HasDatabaseFailure(Exception? failure)
    {
        for (; failure is not null; failure = failure.InnerException)
            if (failure is DbException)
                return true;

        return false;
    }
}
