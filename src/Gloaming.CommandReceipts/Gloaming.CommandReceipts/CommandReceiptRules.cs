using System.Text.Unicode;

namespace Gloaming.CommandReceipts;

// The text rule for key text, comparison input and result payloads: every store must return
// exactly what it was given. PostgreSQL text can't hold NUL, Npgsql refuses an unpaired
// surrogate, and SqlClient and Microsoft.Data.Sqlite replace it with U+FFFD.
internal static class CommandReceiptRules
{
    private const string TextRule = "Receipt text must be well-formed UTF-16 and contain no NUL.";

    internal static void ValidateText(string text, string paramName)
    {
        if (!IsStorable(text))
            throw new ArgumentException(TextRule, paramName);
    }

    internal static bool IsStorable(string text) =>
        !text.Contains('\0', StringComparison.Ordinal) && Utf16.IsValid(text);
}
