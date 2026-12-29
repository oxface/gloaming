using System.Data.Common;

namespace Gloaming.AdoNet.StorageAuthoring;

/// <summary>Reports the caller's cancellation of exactly one call to an ADO.NET driver.</summary>
/// <remarks>
/// A driver can report a command that the caller cancelled as a <see cref="DbException"/>, as an
/// <see cref="InvalidOperationException"/> or as a cancellation without the token, depending on the
/// moment. Consumer code and a storage package itself throw an
/// <see cref="InvalidOperationException"/> for reasons of their own, so keep both outside; for work that
/// runs consumer code use <see cref="DatabaseCancellation"/>.
/// </remarks>
public static class DriverCallCancellation
{
    /// <summary>Awaits a driver call, and throws <see cref="OperationCanceledException"/> with the
    /// caller's token when the call failed after the caller cancelled.</summary>
    /// <remarks>
    /// When the token is cancelled and the call threw, these exceptions are translated:
    /// <list type="bullet">
    /// <item><description>a <see cref="DbException"/>;</description></item>
    /// <item><description>an <see cref="InvalidOperationException"/>;</description></item>
    /// <item><description>an <see cref="OperationCanceledException"/> that does not carry the caller's
    /// token.</description></item>
    /// </list>
    /// Everything else is thrown unchanged: an <see cref="OperationCanceledException"/> that carries the
    /// caller's token, an exception of any other type, also one that only has a <see cref="DbException"/>
    /// as its inner exception, and every failure while the token is not cancelled. The token is checked
    /// when the failure is observed. A successful task keeps its result.
    /// <para>
    /// The exception does not tell why the call failed: a database error that has another cause, such as
    /// a unique violation, is translated too when the token is cancelled by then. An exception that is
    /// thrown before the call has returned its task is not seen here. Start a call that can throw
    /// synchronously, including an override of a driver method, in an <c>async</c> function. The methods
    /// for a command do that themselves.
    /// </para>
    /// </remarks>
    /// <param name="driverCall">The call, started with <paramref name="cancellationToken"/>.</param>
    /// <param name="cancellationToken">The caller's token, the same one that the call was started
    /// with.</param>
    /// <returns>A task that completes when the call has completed.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="driverCall"/> is null.</exception>
    /// <exception cref="OperationCanceledException">The task reported cancellation, or the caller's token
    /// was cancelled when a qualifying failure was observed. A translated failure is the inner
    /// exception.</exception>
    public static async Task AwaitAndTranslateAsync(
        Task driverCall,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(driverCall);

        try
        {
            await driverCall;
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

    /// <summary>Awaits a driver call that returns a result, and throws
    /// <see cref="OperationCanceledException"/> with the caller's token when the call failed after the
    /// caller cancelled.</summary>
    /// <remarks>It translates what
    /// <see cref="AwaitAndTranslateAsync(Task, CancellationToken)"/> does.</remarks>
    /// <typeparam name="T">What the call returns.</typeparam>
    /// <param name="driverCall">The call, started with <paramref name="cancellationToken"/>.</param>
    /// <param name="cancellationToken">The caller's token, the same one that the call was started
    /// with.</param>
    /// <returns>The call's result.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="driverCall"/> is null.</exception>
    /// <exception cref="OperationCanceledException">The task reported cancellation, or the caller's token
    /// was cancelled when a qualifying failure was observed. A translated failure is the inner
    /// exception.</exception>
    public static async Task<T> AwaitAndTranslateAsync<T>(
        Task<T> driverCall,
        CancellationToken cancellationToken
    )
    {
        await AwaitAndTranslateAsync((Task)driverCall, cancellationToken);
        return await driverCall;
    }

    /// <summary>Executes a command that returns no rows, and reports the caller's cancellation of it.</summary>
    /// <remarks>It translates what
    /// <see cref="AwaitAndTranslateAsync(Task, CancellationToken)"/> does, also what the driver throws before
    /// it returns its task.</remarks>
    /// <param name="command">The command, with its text and parameters set.</param>
    /// <param name="cancellationToken">The caller's token, which the driver receives too.</param>
    /// <returns>The number of rows that the driver reports.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="command"/> is null.</exception>
    /// <exception cref="OperationCanceledException">The task reported cancellation, or the caller's token
    /// was cancelled when a qualifying failure was observed. A translated failure is the inner
    /// exception.</exception>
    public static async Task<int> ExecuteNonQueryAsync(
        DbCommand command,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(command);

        return await AwaitAndTranslateAsync(
            DriverCalls.ExecuteNonQueryAsync(command, cancellationToken),
            cancellationToken
        );
    }

    /// <summary>Executes a command that returns one value, and reports the caller's cancellation of it.</summary>
    /// <remarks>It translates what
    /// <see cref="AwaitAndTranslateAsync(Task, CancellationToken)"/> does, also what the driver throws before
    /// it returns its task.</remarks>
    /// <param name="command">The command, with its text and parameters set.</param>
    /// <param name="cancellationToken">The caller's token, which the driver receives too.</param>
    /// <returns>The first column of the first row, or null when there is no row.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="command"/> is null.</exception>
    /// <exception cref="OperationCanceledException">The task reported cancellation, or the caller's token
    /// was cancelled when a qualifying failure was observed. A translated failure is the inner
    /// exception.</exception>
    public static async Task<object?> ExecuteScalarAsync(
        DbCommand command,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(command);

        return await AwaitAndTranslateAsync(
            DriverCalls.ExecuteScalarAsync(command, cancellationToken),
            cancellationToken
        );
    }
}
