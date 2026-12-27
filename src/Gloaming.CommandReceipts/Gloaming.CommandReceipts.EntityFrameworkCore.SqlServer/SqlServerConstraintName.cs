namespace Gloaming.CommandReceipts.EntityFrameworkCore.SqlServer;

// The name of a constraint of a SQL Server table. SQL Server keeps constraint names unique in a
// schema, so each holds the table's. A table's DDL text and its EF mapping call this, so both give a
// constraint the same name and a later migration finds it.
internal static class SqlServerConstraintName
{
    // SQL Server identifiers hold at most 128 characters; a longer name fails every statement.
    internal const int MaxIdentifierLength = 128;

    // A ] of the table's name becomes ), because EF doesn't double a ] in the name of a default, and
    // tables whose names differ only by a ] still get two names. The table's name is cut where the
    // whole would be too long, and never inside a character of two code units.
    internal static string Of(string start, string table, string end = "")
    {
        string name = table.Replace(']', ')');
        int length = Math.Min(name.Length, MaxIdentifierLength - start.Length - end.Length);
        if (length < name.Length && char.IsHighSurrogate(name[length - 1]))
            length--;

        return start + name[..length] + end;
    }
}
