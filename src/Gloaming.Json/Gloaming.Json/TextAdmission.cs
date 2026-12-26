namespace Gloaming.Json;

/// <summary>
/// Checks identity and label text, such as keys, names and correlation identifiers, before it is
/// stored as text.
/// </summary>
public static class TextAdmission
{
    private const char SurrogateFirst = '\ud800';
    private const char SurrogateLast = '\udfff';

    /// <summary>
    /// The most UTF-16 code units (<see cref="string.Length"/>) admitted text can have: 256.
    /// </summary>
    /// <remarks>
    /// A surrogate pair counts as two, so admitted text has at most 768 bytes of UTF-8.
    /// </remarks>
    public const int MaxLength = 256;

    /// <summary>
    /// Refuses text that is too long or that some supported database cannot store.
    /// </summary>
    /// <param name="value">
    /// The text to admit. <see langword="null"/> is admitted, and blank text is not checked;
    /// reject either in the caller when the value is required.
    /// </param>
    /// <param name="paramName">
    /// The caller's parameter name, reported as <see cref="ArgumentException.ParamName"/> of a
    /// rejection. Rejection messages never include the value.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="paramName"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="value"/> is longer than 256 UTF-16 code units, or contains NUL or an
    /// unpaired surrogate; or <paramref name="paramName"/> is blank.
    /// </exception>
    /// <remarks>
    /// Admitted text has at most 256 UTF-16 code units, no NUL character, which not every supported
    /// database can store as text, and no surrogate outside a high-low pair, which has no UTF-8
    /// encoding. The limit is fixed. The rule does not rewrite text: callers reject it, because
    /// business identities and names cannot be changed without changing their meaning. The check
    /// assumes a UTF-8 database encoding and knows nothing of a column's own limits.
    /// </remarks>
    public static void Admit(string? value, string paramName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(paramName);
        if (value is null)
            return;

        // Checked first, so an oversized value is never scanned.
        if (value.Length > MaxLength)
            throw new ArgumentException("Text cannot exceed 256 UTF-16 code units.", paramName);

        if (value.Contains('\0', StringComparison.Ordinal))
            throw new ArgumentException("Text cannot contain NUL characters.", paramName);

        if (!IsWellFormed(value))
            throw new ArgumentException(
                "Text cannot contain an unpaired surrogate, which has no UTF-8 encoding.",
                paramName
            );
    }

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
