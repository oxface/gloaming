using System.Data.Common;

namespace Gloaming.Tenancy.EntityFrameworkCore.Postgres;

// For one query: its statement, its rows and the disposal of its reader. The disposal belongs to the
// read, because it receives what the database still sends after the last row, and can fail there. Each
// driver call is translated by itself, so an exception that a row function throws stays what it is.
internal static class DriverRows
{
    internal static async Task<List<TRow>> ReadAsync<TRow>(
        DbCommand command,
        Func<DbDataReader, TRow> row,
        CancellationToken cancellationToken
    )
    {
        List<TRow> rows = [];
        await ReadSetsAsync(command, [reader => rows.Add(row(reader))], cancellationToken);
        return rows;
    }

    // Takes a row function for each result set, in the order of the sets.
    internal static async Task ReadSetsAsync(
        DbCommand command,
        Action<DbDataReader>[] sets,
        CancellationToken cancellationToken
    )
    {
        var reader = await DriverCallCancellation.RunAsync(
            command.ExecuteReaderAsync,
            cancellationToken
        );
        try
        {
            for (int set = 0; set < sets.Length; set++)
            {
                if (set > 0)
                    await DriverCallCancellation.RunAsync(
                        reader.NextResultAsync,
                        cancellationToken
                    );

                while (await DriverCallCancellation.RunAsync(reader.ReadAsync, cancellationToken))
                    sets[set](reader);
            }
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

        await DriverCallCancellation.RunAsync(
            async _ =>
            {
                await reader.DisposeAsync();
                return true;
            },
            cancellationToken
        );
    }
}
