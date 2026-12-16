namespace Gloaming.CommandReceipts;

/// <summary>A consumer-selected logical action, scoped independently of transport or entity identity.</summary>
public sealed record CommandReceiptKey
{
    /// <summary>Constructs an immutable key. Scope is attribution, not authentication or admission.</summary>
    public CommandReceiptKey(string scopeKey, string operation, Guid operationId)
    {
        ValidateText(scopeKey, 256);
        ValidateText(operation, 128);
        ArgumentOutOfRangeException.ThrowIfEqual(operationId, Guid.Empty);

        ScopeKey = scopeKey;
        Operation = operation;
        OperationId = operationId;
    }

    /// <summary>Consumer-selected tenant or other admitted namespace: at most 256 UTF-16 code units of well-formed text, with no NUL and no trailing space.</summary>
    public string ScopeKey { get; }

    /// <summary>Stable command kind within that namespace: at most 128 UTF-16 code units of well-formed text, with no NUL and no trailing space.</summary>
    public string Operation { get; }

    /// <summary>Stable identity of one action; equal retries reuse it.</summary>
    public Guid OperationId { get; }

    // Every store must keep distinct keys distinct. SQL Server compares nvarchar ignoring
    // trailing spaces, Microsoft.Data.Sqlite replaces an unpaired surrogate with U+FFFD and
    // PostgreSQL text can't hold NUL.
    private static void ValidateText(string text, int maximum)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);

        if (
            text.Length > maximum
            || text.Contains('\0', StringComparison.Ordinal)
            || text[^1] == ' '
            || !IsWellFormed(text)
        )
            throw new ArgumentException(
                "Receipt key text exceeds its limit, is not well-formed UTF-16, or contains NUL or a trailing space.",
                nameof(text)
            );
    }

    private static bool IsWellFormed(string text)
    {
        for (int index = 0; index < text.Length; index++)
        {
            if (!char.IsSurrogate(text[index]))
                continue;
            if (!char.IsSurrogatePair(text, index))
                return false;
            index++;
        }

        return true;
    }
}
