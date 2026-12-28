namespace Gloaming.AdoNet.SqlServer.StorageAuthoring;

/// <summary>Checks a name before it becomes a SQL Server identifier.</summary>
/// <remarks>SQL Server refuses a longer name in every statement.</remarks>
public static class SqlServerIdentifier
{
    /// <summary>The maximum length of a SQL Server identifier in UTF-16 code units.</summary>
    public const int MaxLength = 128;

    /// <summary>Refuses a name that is blank, contains NUL or is longer than
    /// <see cref="MaxLength"/>.</summary>
    /// <param name="identifier">The name, unquoted.</param>
    /// <param name="paramName">The parameter that the exception names.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException">The name is blank, contains NUL or is too long.</exception>
    public static void Require(string identifier, string paramName)
    {
        ArgumentNullException.ThrowIfNull(paramName);
        ArgumentNullException.ThrowIfNull(identifier, paramName);

        if (
            string.IsNullOrWhiteSpace(identifier)
            || identifier.Contains('\0', StringComparison.Ordinal)
            || identifier.Length > MaxLength
        )
            throw new ArgumentException(
                "Use a nonblank SQL Server identifier of at most 128 UTF-16 code units with no NUL character.",
                paramName
            );
    }
}
