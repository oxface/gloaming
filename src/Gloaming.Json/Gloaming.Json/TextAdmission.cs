namespace Gloaming.Json;

/// <summary>
/// Admits identity and label text, such as keys, names and correlation identifiers, for durable
/// storage as PostgreSQL text: at most 256 UTF-16 code units that PostgreSQL text can store.
/// </summary>
public static class TextAdmission
{
    private const int Length = 256;

    private const char SurrogateFirst = '\ud800';
    private const char SurrogateLast = '\udfff';

    /// <summary>
    /// The most UTF-16 code units (<see cref="string.Length"/>) admitted text can have: 256. A
    /// surrogate pair counts as two, so admitted text has at most 768 bytes of UTF-8.
    /// </summary>
    public static int MaximumLength => Length;

    /// <summary>
    /// Admits text of at most 256 UTF-16 code units that contains no NUL character and no
    /// surrogate outside a high-low pair. PostgreSQL text cannot hold NUL, and providers send
    /// text as strict UTF-8, which has no encoding for an unpaired surrogate. The limit is fixed.
    /// </summary>
    /// <param name="value">
    /// The text to admit. <see langword="null"/> is admitted, and blank text is not checked;
    /// reject either in the caller when the value is required.
    /// </param>
    /// <param name="paramName">
    /// The caller's parameter name, reported as <see cref="ArgumentException.ParamName"/> of a
    /// rejection. Rejection messages never include the value.
    /// </param>
    /// <exception cref="ArgumentException">
    /// <paramref name="value"/> is longer than 256 UTF-16 code units, or contains NUL or an
    /// unpaired surrogate; or <paramref name="paramName"/> is blank.
    /// </exception>
    /// <remarks>
    /// The rule does not rewrite text: callers reject it, because business identities and names
    /// cannot be changed without changing their meaning. Admission assumes a UTF-8 database
    /// encoding and checks no other column.
    /// </remarks>
    public static void Admit(string? value, string paramName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(paramName);
        if (value is null)
            return;

        // Checked first, so an oversized value is never scanned.
        if (value.Length > Length)
            throw new ArgumentException("Text cannot exceed 256 UTF-16 code units.", paramName);

        if (value.Contains('\0', StringComparison.Ordinal))
            throw new ArgumentException(
                "Text cannot contain NUL characters, which PostgreSQL text cannot store.",
                paramName
            );

        if (!IsWellFormed(value))
            throw new ArgumentException(
                "Text cannot contain an unpaired surrogate, which has no UTF-8 encoding for PostgreSQL text.",
                paramName
            );
    }

    // Well-formed UTF-16: every high surrogate is immediately followed by a low surrogate, and
    // no low surrogate appears on its own.
    private static bool IsWellFormed(string value)
    {
        int index = value.AsSpan().IndexOfAnyInRange(SurrogateFirst, SurrogateLast);
        if (index < 0)
            return true;

        for (; index < value.Length; index++)
        {
            char character = value[index];
            if (!char.IsSurrogate(character))
                continue;
            if (
                !char.IsHighSurrogate(character)
                || index + 1 == value.Length
                || !char.IsLowSurrogate(value[index + 1])
            )
                return false;
            index++;
        }

        return true;
    }
}
