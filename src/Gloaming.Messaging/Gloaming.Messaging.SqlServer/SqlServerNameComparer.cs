namespace Gloaming.Messaging.SqlServer;

// Compares the names of tables and schemas as SQL Server does under a collation that ignores case,
// as its default does: as if spaces followed the shorter name.
internal sealed class SqlServerNameComparer : IEqualityComparer<string>
{
    internal static readonly SqlServerNameComparer Instance = new();

    public bool Equals(string? x, string? y) =>
        x is null || y is null
            ? x is null && y is null
            : StringComparer.OrdinalIgnoreCase.Equals(Fold(x), Fold(y));

    public int GetHashCode(string name) => StringComparer.OrdinalIgnoreCase.GetHashCode(Fold(name));

    private static string Fold(string name) => name.TrimEnd(' ');
}
