using System.Runtime.CompilerServices;
using System.Text.Unicode;

namespace Gloaming.CommandReceipts;

/// <summary>The receipt rules every store applies, for authors of a receipt store. A store keeps
/// its own SQL, locking and type mapping, and calls these so that input and results mean the
/// same on every database.</summary>
public static class CommandReceiptRules
{
    private const string TextRule = "Receipt text must be well-formed UTF-16 and contain no NUL.";

    /// <summary>Refuses comparison input that some store could not keep exactly: PostgreSQL text
    /// can't hold NUL, Npgsql refuses an unpaired surrogate, and SqlClient and
    /// Microsoft.Data.Sqlite replace it with U+FFFD, so a retry with the same input would
    /// conflict and a different input could replay. Call it before taking the receipt lock and
    /// before inserting, so no refused input is granted execution or stored.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="input"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="input"/> contains NUL or is not
    /// well-formed UTF-16.</exception>
    public static void ValidateInput(
        string input,
        [CallerArgumentExpression(nameof(input))] string? paramName = null
    )
    {
        ArgumentNullException.ThrowIfNull(input, paramName);

        ValidateText(input, paramName);
    }

    /// <summary>Decides an attempt against the receipt retained for its key: returns the
    /// retained result when <paramref name="retainedInput"/> is ordinally equal to
    /// <paramref name="input"/>, and otherwise throws without disclosing either input.</summary>
    /// <exception cref="CommandReceiptConflictException">The retained input differs.</exception>
    public static CommandReceiptContent Replay(
        string input,
        string retainedInput,
        int formatVersion,
        string retainedPayload
    )
    {
        if (!string.Equals(retainedInput, input, StringComparison.Ordinal))
            throw new CommandReceiptConflictException();

        return new(formatVersion, retainedPayload);
    }

    internal static void ValidateText(string text, string? paramName)
    {
        if (!IsStorable(text))
            throw new ArgumentException(TextRule, paramName);
    }

    internal static bool IsStorable(string text) =>
        !text.Contains('\0', StringComparison.Ordinal) && Utf16.IsValid(text);
}
