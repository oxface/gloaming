using System.Text;

namespace Gloaming.AdoNet.Postgres.StorageAuthoring;

/// <summary>Checks a name before it becomes a PostgreSQL identifier.</summary>
/// <remarks>PostgreSQL cuts a longer name without an error, so that two long names could mean one
/// table.</remarks>
public static class PostgresIdentifier
{
    /// <summary>The length in UTF-8 bytes of PostgreSQL's longest identifier.</summary>
    public const int MaxBytes = 63;

    /// <summary>Tells whether PostgreSQL keeps the whole of a name.</summary>
    /// <param name="identifier">The name, unquoted.</param>
    /// <returns>Whether the name has at most <see cref="MaxBytes"/> UTF-8 bytes.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="identifier"/> is null.</exception>
    public static bool Fits(string identifier)
    {
        ArgumentNullException.ThrowIfNull(identifier);

        return Encoding.UTF8.GetByteCount(identifier) <= MaxBytes;
    }

    /// <summary>Refuses a name that is blank, contains NUL or is longer than
    /// <see cref="MaxBytes"/>.</summary>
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
            || !Fits(identifier)
        )
            throw new ArgumentException(
                "Use a nonblank PostgreSQL identifier of at most 63 UTF-8 bytes with no NUL character.",
                paramName
            );
    }
}
