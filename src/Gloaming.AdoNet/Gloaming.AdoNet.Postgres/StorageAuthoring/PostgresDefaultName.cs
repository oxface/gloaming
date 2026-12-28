using System.Text;

namespace Gloaming.AdoNet.Postgres.StorageAuthoring;

/// <summary>Gives the names that PostgreSQL gives the keys, checks and indexes that a DDL text leaves
/// unnamed.</summary>
/// <remarks>An EF mapping that names them the same finds them, in a later migration, in a table that was
/// created from the DDL text.</remarks>
public static class PostgresDefaultName
{
    /// <summary>Gives the name of one key, check or index.</summary>
    /// <remarks>PostgreSQL's rule: the parts are joined by <c>_</c>, and the longer of the table's name and
    /// the column names loses bytes until the whole fits in <see cref="PostgresIdentifier.MaxBytes"/>. No
    /// character is split. PostgreSQL adds a number to the label when the name is taken, and this
    /// doesn't.</remarks>
    /// <param name="table">The table's name, unquoted.</param>
    /// <param name="columns">The column names, joined by <c>_</c>; empty for a primary key, whose name has
    /// none. ASCII only.</param>
    /// <param name="label">What PostgreSQL ends the name with, such as <c>pkey</c>, <c>check</c> or
    /// <c>idx</c>. ASCII only, at most 61 bytes. Truncation can remove the whole table or
    /// column part.</param>
    /// <returns>The name, unquoted.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="columns"/> or <paramref name="label"/> has a
    /// character outside ASCII, or <paramref name="label"/> exceeds 61 bytes.</exception>
    public static string Of(string table, string columns, string label)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(label);

        // The cut counts bytes and takes one for each character of the column names.
        if (!Ascii.IsValid(columns))
            throw new ArgumentException("Use column names in ASCII.", nameof(columns));

        if (!Ascii.IsValid(label) || label.Length + 2 > PostgresIdentifier.MaxBytes)
            throw new ArgumentException("Use an ASCII label of at most 61 bytes.", nameof(label));

        byte[] name = Encoding.UTF8.GetBytes(table);
        string separator = columns.Length > 0 ? "_" : "";
        int available = PostgresIdentifier.MaxBytes - separator.Length - 1 - label.Length;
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
