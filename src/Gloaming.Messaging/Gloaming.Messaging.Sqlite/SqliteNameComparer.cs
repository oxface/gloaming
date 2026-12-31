namespace Gloaming.Messaging.Sqlite;

// Compares the names of tables and attached databases as SQLite does: it folds the case of the ASCII
// letters only, so "Å" and "å" are two tables.
internal sealed class SqliteNameComparer : IEqualityComparer<string>
{
    internal static readonly SqliteNameComparer Instance = new();

    public bool Equals(string? x, string? y) =>
        x is null || y is null
            ? x is null && y is null
            : StringComparer.Ordinal.Equals(Fold(x), Fold(y));

    public int GetHashCode(string name) => StringComparer.Ordinal.GetHashCode(Fold(name));

    private static string Fold(string name) =>
        string.Concat(
            name.Select(unit => char.IsAsciiLetterUpper(unit) ? (char)(unit | 0x20) : unit)
        );
}
