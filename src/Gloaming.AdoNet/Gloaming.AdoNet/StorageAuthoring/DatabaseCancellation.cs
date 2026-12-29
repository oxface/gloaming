using System.Data.Common;

namespace Gloaming.AdoNet.StorageAuthoring;

/// <summary>Reports the caller's cancellation of work that can run consumer code beside its database
/// calls.</summary>
/// <remarks>
/// A driver, or EF around it, can report a statement that the caller cancelled as a
/// <see cref="DbException"/>. Consumer code throws an <see cref="InvalidOperationException"/> for
/// reasons of its own, so that one stays what it is; for exactly one call to a driver use
/// <see cref="DriverCallCancellation"/>. The methods for a command and a reader are for a driver that
/// reports a cancellation in no way but these two, such as Microsoft.Data.Sqlite.
/// </remarks>
public static class DatabaseCancellation
{
    /// <summary>Awaits work, and throws <see cref="OperationCanceledException"/> with the caller's token
    /// when it failed with a database failure after the caller cancelled.</summary>
    /// <remarks>
    /// When the token is cancelled and the work threw, these exceptions are translated:
    /// <list type="bullet">
    /// <item><description>an exception that is a <see cref="DbException"/> or has one in its chain of
    /// inner exceptions;</description></item>
    /// <item><description>an <see cref="OperationCanceledException"/> that does not carry the caller's
    /// token.</description></item>
    /// </list>
    /// Everything else is thrown unchanged: an <see cref="OperationCanceledException"/> that carries the
    /// caller's token, an exception of any other type, and every failure while the token is not
    /// cancelled. The token is checked when the failure is observed. A successful task keeps its result.
    /// <para>
    /// The exception does not tell why the work failed: a database error that has another cause, such as
    /// a unique violation, is translated too when the token is cancelled by then. An exception that is
    /// thrown before the work has returned its task is not seen here, so start code that can do that in
    /// an <c>async</c> function.
    /// </para>
    /// </remarks>
    /// <param name="work">The work, started with <paramref name="cancellationToken"/>.</param>
    /// <param name="cancellationToken">The caller's token, the same one that the work was started
    /// with.</param>
    /// <returns>A task that completes when the work has completed.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="work"/> is null.</exception>
    /// <exception cref="OperationCanceledException">The task reported cancellation, or the caller's token
    /// was cancelled when a qualifying failure was observed. A translated failure is the inner
    /// exception.</exception>
    public static async Task AwaitAndTranslateAsync(Task work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);

        try
        {
            await work;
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

    /// <summary>Awaits work that returns a result, and throws <see cref="OperationCanceledException"/>
    /// with the caller's token when it failed with a database failure after the caller
    /// cancelled.</summary>
    /// <remarks>It translates what
    /// <see cref="AwaitAndTranslateAsync(Task, CancellationToken)"/> does.</remarks>
    /// <typeparam name="T">What the work returns.</typeparam>
    /// <param name="work">The work, started with <paramref name="cancellationToken"/>.</param>
    /// <param name="cancellationToken">The caller's token, the same one that the work was started
    /// with.</param>
    /// <returns>The work's result.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="work"/> is null.</exception>
    /// <exception cref="OperationCanceledException">The task reported cancellation, or the caller's token
    /// was cancelled when a qualifying failure was observed. A translated failure is the inner
    /// exception.</exception>
    public static async Task<T> AwaitAndTranslateAsync<T>(
        Task<T> work,
        CancellationToken cancellationToken
    )
    {
        await AwaitAndTranslateAsync((Task)work, cancellationToken);
        return await work;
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

    /// <summary>Executes a command that returns rows, and reports the caller's cancellation of it.</summary>
    /// <remarks>It translates what
    /// <see cref="AwaitAndTranslateAsync(Task, CancellationToken)"/> does, also what the driver throws before
    /// it returns its task.</remarks>
    /// <param name="command">The command, with its text and parameters set.</param>
    /// <param name="cancellationToken">The caller's token, which the driver receives too.</param>
    /// <returns>The reader, which the caller disposes.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="command"/> is null.</exception>
    /// <exception cref="OperationCanceledException">The task reported cancellation, or the caller's token
    /// was cancelled when a qualifying failure was observed. A translated failure is the inner
    /// exception.</exception>
    public static async Task<DbDataReader> ExecuteReaderAsync(
        DbCommand command,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(command);

        return await AwaitAndTranslateAsync(
            DriverCalls.ExecuteReaderAsync(command, cancellationToken),
            cancellationToken
        );
    }

    /// <summary>Advances a reader to its next row, and reports the caller's cancellation of it.</summary>
    /// <remarks>It translates what
    /// <see cref="AwaitAndTranslateAsync(Task, CancellationToken)"/> does, also what the driver throws before
    /// it returns its task.</remarks>
    /// <param name="reader">The reader.</param>
    /// <param name="cancellationToken">The caller's token, which the driver receives too.</param>
    /// <returns>True when there is another row.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="reader"/> is null.</exception>
    /// <exception cref="OperationCanceledException">The task reported cancellation, or the caller's token
    /// was cancelled when a qualifying failure was observed. A translated failure is the inner
    /// exception.</exception>
    public static async Task<bool> ReadAsync(
        DbDataReader reader,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(reader);

        return await AwaitAndTranslateAsync(
            DriverCalls.ReadAsync(reader, cancellationToken),
            cancellationToken
        );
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
