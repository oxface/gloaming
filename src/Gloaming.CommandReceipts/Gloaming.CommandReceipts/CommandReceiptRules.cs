using System.Text;
using System.Text.Unicode;

namespace Gloaming.CommandReceipts;

// The text rule for key text, comparison input and result payloads: every store must return
// exactly what it was given. PostgreSQL text can't hold NUL, Npgsql refuses an unpaired
// surrogate, and SqlClient and Microsoft.Data.Sqlite replace it with U+FFFD. Comparison input
// and result payloads also have a fixed size budget: receipts are kept for the module's
// lifetime, and every replay reads both back.
internal static class CommandReceiptRules
{
    private const string TextRule = "Receipt text must be well-formed UTF-16 and contain no NUL.";

    private static readonly string BudgetRule =
        $"Receipt text must be at most {CommandReceiptStore.MaxTextBytes} bytes in UTF-8.";

    internal static void ValidateText(string text, string paramName)
    {
        if (!IsStorable(text))
            throw new ArgumentException(TextRule, paramName);

        // Each UTF-16 code unit takes at least one UTF-8 byte, so a longer string needs no count.
        if (
            text.Length > CommandReceiptStore.MaxTextBytes
            || Encoding.UTF8.GetByteCount(text) > CommandReceiptStore.MaxTextBytes
        )
            throw new ArgumentException(BudgetRule, paramName);
    }

    internal static bool IsStorable(string text) =>
        !text.Contains('\0', StringComparison.Ordinal) && Utf16.IsValid(text);
}
