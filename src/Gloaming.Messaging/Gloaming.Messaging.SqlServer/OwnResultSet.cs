using System.Data.Common;

namespace Gloaming.Messaging.SqlServer;

// For a command that changes rows and selects its answer last. A trigger can return result sets of
// its own, which arrive before that answer, so the answer is the last set of the command. A name in
// its first column checks that: without the name the answer is missing, and no other set is taken
// for it.
internal static class OwnResultSet
{
    // The name of the first column, for the command's text.
    internal const string Marker = "gloaming_message_id";

    // The rows as the driver's values. Only the end of the command tells which set was the last, and a
    // trigger's set can have the name too, so the caller converts the values afterwards. Reading to
    // the end also throws the error that a trigger raises after a result set.
    internal static async Task<IReadOnlyList<object[]>> ReadAsync(
        DbCommand command,
        CancellationToken cancellationToken
    )
    {
        List<object[]>? rows;
        var reader = await DriverCallCancellation.RunAsync(
            command.ExecuteReaderAsync,
            cancellationToken
        );
        try
        {
            do
            {
                rows = reader.FieldCount > 0 && reader.GetName(0) == Marker ? [] : null;
                while (await DriverCallCancellation.RunAsync(reader.ReadAsync, cancellationToken))
                {
                    if (rows is null)
                        continue;

                    object[] values = new object[reader.FieldCount];
                    reader.GetValues(values);
                    rows.Add(values);
                }
            } while (
                await DriverCallCancellation.RunAsync(reader.NextResultAsync, cancellationToken)
            );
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

        return rows
            ?? throw new InvalidOperationException(
                $"SQL Server's answer did not end with the statement's own result set, whose first column is {Marker}."
            );
    }
}
