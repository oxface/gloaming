using System.Data.Common;
using System.Globalization;

namespace Gloaming.Tests.Infrastructure;

// Everything that tables hold, as text to compare with an earlier reading.
public static class StoredRows
{
    // Only quoted table names of a suite are passed.
    public static async Task<List<string>> ReadAsync(
        DbConnection connection,
        IEnumerable<string> tables,
        CancellationToken cancellationToken
    )
    {
        List<string> rows = [];
        foreach (string table in tables)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT * FROM {table}";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var values = new object[reader.FieldCount];
                reader.GetValues(values);
                rows.Add(
                    string.Join(
                        '|',
                        values
                            .Select(value => Convert.ToString(value, CultureInfo.InvariantCulture))
                            .Prepend(table)
                    )
                );
            }
        }

        rows.Sort(StringComparer.Ordinal);
        return rows;
    }
}
