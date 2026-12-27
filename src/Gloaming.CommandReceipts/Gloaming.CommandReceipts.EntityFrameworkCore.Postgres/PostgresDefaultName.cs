using System.Text;

namespace Gloaming.CommandReceipts.EntityFrameworkCore.Postgres;

// The names that PostgreSQL gives the keys, checks and indexes that a DDL text leaves unnamed. An EF
// mapping names them the same, so that a later migration finds them in a table that was created from
// the text.
internal static class PostgresDefaultName
{
    // The length in bytes of PostgreSQL's longest identifier; it truncates a longer one.
    internal const int MaxIdentifierBytes = 63;

    // PostgreSQL's rule: the longer of the table's name and the column names loses bytes until the
    // whole fits, and no character is split. A primary key's name has no column names. The column
    // names are ASCII.
    internal static string Of(string table, string columns, string label)
    {
        byte[] name = Encoding.UTF8.GetBytes(table);
        string separator = columns.Length > 0 ? "_" : "";
        int available = MaxIdentifierBytes - separator.Length - 1 - label.Length;
        int tableBytes = name.Length;
        int columnBytes = columns.Length;
        while (tableBytes + columnBytes > available)
        {
            if (tableBytes > columnBytes)
                tableBytes--;
            else
                columnBytes--;
        }

        while (tableBytes < name.Length && (name[tableBytes] & 0xC0) == 0x80)
            tableBytes--;

        string cut = Encoding.UTF8.GetString(name, 0, tableBytes);
        return $"{cut}{separator}{columns[..columnBytes]}_{label}";
    }
}
