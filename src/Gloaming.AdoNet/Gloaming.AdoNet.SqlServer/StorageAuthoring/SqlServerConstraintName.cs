namespace Gloaming.AdoNet.SqlServer.StorageAuthoring;

/// <summary>Gives the names of the constraints of a SQL Server table.</summary>
/// <remarks>SQL Server keeps constraint names unique in a schema, so each holds the table's name. A
/// table's DDL text and its EF mapping both take the name from here, so that a later migration finds the
/// constraint.</remarks>
public static class SqlServerConstraintName
{
    /// <summary>Gives the name of one constraint.</summary>
    /// <remarks>
    /// The table's name is cut where the whole would be longer than
    /// <see cref="SqlServerIdentifier.MaxLength"/>, and never inside a character of two code units.
    /// <para>
    /// A <c>]</c> of the table's name becomes <c>)</c>, because EF doesn't double a <c>]</c> in the name
    /// of a default. Replacement and truncation can cause collisions. For example, <c>a]b</c> and
    /// <c>a)b</c> give the same name.
    /// </para>
    /// </remarks>
    /// <param name="start">What the name starts with, such as <c>pk_</c>.</param>
    /// <param name="table">The table's name, unquoted.</param>
    /// <param name="end">What the name ends with, such as <c>_format_version</c>.</param>
    /// <returns>The name, unquoted. Quote it where it enters a SQL text.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="start"/> and <paramref name="end"/> together
    /// leave no room for the table's name.</exception>
    public static string Of(string start, string table, string end = "")
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(end);

        int available = SqlServerIdentifier.MaxLength - start.Length - end.Length;
        if (available <= 0)
            throw new ArgumentException(
                "Use a start and an end that leave room for the table's name.",
                nameof(end)
            );

        string name = table.Replace(']', ')');
        int length = Math.Min(name.Length, available);
        if (length < name.Length && char.IsHighSurrogate(name[length - 1]))
            length--;

        return start + name[..length] + end;
    }
}
