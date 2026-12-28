using System.Data.Common;

namespace Gloaming.AdoNet.StorageAuthoring;

/// <summary>Runs one command that returns rows, and reads every row before it returns.</summary>
/// <remarks>
/// The disposal of the reader belongs to the read, because it receives what the database still sends
/// after the last row, and can fail there. A failing disposal never replaces the failure of the read
/// before it. Execution, row and result advances and disposal use <see cref="DriverCallCancellation"/>.
/// Metadata access, value access and row functions propagate their own exceptions.
/// </remarks>
public static class DriverRows
{
    /// <summary>Reads the rows of a command that returns one result set.</summary>
    /// <typeparam name="TRow">What a row becomes.</typeparam>
    /// <param name="command">The command, with its text and parameters set.</param>
    /// <param name="row">Makes the value of the reader's current row. It is called once for each row, and
    /// must not advance the reader.</param>
    /// <param name="cancellationToken">Cancels the statement and the read.</param>
    /// <returns>The rows in the order in which they arrived; empty when there are none.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="DbException">The database refused the statement.</exception>
    /// <exception cref="OperationCanceledException">The caller cancelled before the reader was disposed.
    /// When the driver reported that as another exception, that one is the inner
    /// exception.</exception>
    public static async Task<IReadOnlyList<TRow>> ReadAsync<TRow>(
        DbCommand command,
        Func<DbDataReader, TRow> row,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(row);

        return await ReadToTheEndAsync(
            command,
            reader => SetAsync(reader, row, cancellationToken),
            cancellationToken
        );
    }

    /// <summary>Reads the rows of a command that returns two result sets.</summary>
    /// <typeparam name="TFirst">What a row of the first set becomes.</typeparam>
    /// <typeparam name="TSecond">What a row of the second set becomes.</typeparam>
    /// <param name="command">The command, with its text and parameters set.</param>
    /// <param name="first">Makes the value of the current row of the first set. It is called once for each
    /// row, and must not advance the reader.</param>
    /// <param name="second">Makes the value of the current row of the second set, in the same
    /// way.</param>
    /// <param name="cancellationToken">Cancels the statement and the read.</param>
    /// <returns>The rows of both sets, each in the order in which they arrived; a set that the command did
    /// not return is empty.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="DbException">The database refused the statement.</exception>
    /// <exception cref="OperationCanceledException">The caller cancelled before the reader was disposed.
    /// When the driver reported that as another exception, that one is the inner
    /// exception.</exception>
    public static async Task<DriverRowSets<TFirst, TSecond>> ReadSetsAsync<TFirst, TSecond>(
        DbCommand command,
        Func<DbDataReader, TFirst> first,
        Func<DbDataReader, TSecond> second,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);

        return await ReadToTheEndAsync(
            command,
            async reader =>
            {
                var firstRows = await SetAsync(reader, first, cancellationToken);
                IReadOnlyList<TSecond> secondRows = [];
                if (await NextSetAsync(reader, cancellationToken))
                    secondRows = await SetAsync(reader, second, cancellationToken);

                return new DriverRowSets<TFirst, TSecond>(firstRows, secondRows);
            },
            cancellationToken
        );
    }

    /// <summary>Reads the values of the last result set of a command, which its first column
    /// identifies.</summary>
    /// <remarks>
    /// It is for a command that changes rows and selects its answer last. A trigger can return result
    /// sets of its own, which arrive before that answer, and the name of the first column tells a missing
    /// answer from a trigger's set.
    /// <para>
    /// Every row of every set is read, which also throws an error that the database raises after a set.
    /// The values of a row are fetched only in a set whose first column has the name, so a set of a
    /// trigger can hold a type that the client can't read. Only the end of the command tells which set was
    /// the last, and a trigger's set can have the name too, so the values are returned as the driver gave
    /// them, for the caller to convert afterwards.
    /// </para>
    /// </remarks>
    /// <param name="command">The command, with its text and parameters set.</param>
    /// <param name="firstColumn">The name of the first column of the answer, compared
    /// ordinally.</param>
    /// <param name="cancellationToken">Cancels the statement and the read.</param>
    /// <returns>The values of each row, in the order in which the rows arrived, with
    /// <see cref="DBNull"/> for a null.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="InvalidOperationException">The command returned no set, or the first column of its
    /// last one has another name.</exception>
    /// <exception cref="DbException">The database refused the statement.</exception>
    /// <exception cref="OperationCanceledException">The caller cancelled before the reader was disposed.
    /// When the driver reported that as another exception, that one is the inner
    /// exception.</exception>
    public static async Task<IReadOnlyList<IReadOnlyList<object>>> ReadLastSetAsync(
        DbCommand command,
        string firstColumn,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(firstColumn);

        var answer = await ReadToTheEndAsync(
            command,
            async reader =>
            {
                IReadOnlyList<IReadOnlyList<object>>? last;
                do
                {
                    if (reader.FieldCount > 0 && reader.GetName(0) == firstColumn)
                    {
                        last = await SetAsync(reader, Values, cancellationToken);
                    }
                    else
                    {
                        last = null;
                        while (await NextRowAsync(reader, cancellationToken)) { }
                    }
                } while (await NextSetAsync(reader, cancellationToken));

                return last;
            },
            cancellationToken
        );

        return answer
            ?? throw new InvalidOperationException(
                $"The command's answer did not end with its own result set, whose first column is {firstColumn}."
            );
    }

    private static async Task<T> ReadToTheEndAsync<T>(
        DbCommand command,
        Func<DbDataReader, Task<T>> read,
        CancellationToken cancellationToken
    )
    {
        var reader = await DriverCallCancellation.AwaitAndTranslateAsync(
            DriverCalls.ExecuteReaderAsync(command, cancellationToken),
            cancellationToken
        );
        T result;
        try
        {
            result = await read(reader);
        }
        catch
        {
            // A disposal that fails too must not replace the failure of the read.
            try
            {
                await reader.DisposeAsync();
            }
            catch (Exception) { }

            throw;
        }

        await DriverCallCancellation.AwaitAndTranslateAsync(
            DriverCalls.DisposeAsync(reader),
            cancellationToken
        );
        return result;
    }

    private static async Task<IReadOnlyList<TRow>> SetAsync<TRow>(
        DbDataReader reader,
        Func<DbDataReader, TRow> row,
        CancellationToken cancellationToken
    )
    {
        List<TRow> rows = [];
        while (await NextRowAsync(reader, cancellationToken))
            rows.Add(row(reader));

        return rows;
    }

    private static IReadOnlyList<object> Values(DbDataReader reader)
    {
        object[] values = new object[reader.FieldCount];
        reader.GetValues(values);
        return values;
    }

    private static Task<bool> NextRowAsync(
        DbDataReader reader,
        CancellationToken cancellationToken
    ) =>
        DriverCallCancellation.AwaitAndTranslateAsync(
            DriverCalls.ReadAsync(reader, cancellationToken),
            cancellationToken
        );

    private static Task<bool> NextSetAsync(
        DbDataReader reader,
        CancellationToken cancellationToken
    ) =>
        DriverCallCancellation.AwaitAndTranslateAsync(
            DriverCalls.NextResultAsync(reader, cancellationToken),
            cancellationToken
        );
}
