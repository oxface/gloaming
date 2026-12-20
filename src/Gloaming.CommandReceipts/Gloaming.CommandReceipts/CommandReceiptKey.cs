namespace Gloaming.CommandReceipts;

/// <summary>A consumer-selected logical action, scoped independently of transport or entity identity.</summary>
public sealed record CommandReceiptKey
{
    /// <summary>Constructs an immutable key. Scope is attribution, not authentication or admission.</summary>
    public CommandReceiptKey(string scopeKey, string operation, Guid operationId)
    {
        ValidateText(scopeKey, 256, nameof(scopeKey));
        ValidateText(operation, 128, nameof(operation));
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
    // trailing spaces; the shared text rule covers NUL and unpaired surrogates.
    private static void ValidateText(string text, int maximum, string paramName)
    {
        ArgumentException.ThrowIfNullOrEmpty(text, paramName);

        if (text.Length > maximum || text[^1] == ' ' || !CommandReceiptRules.IsStorable(text))
            throw new ArgumentException(
                "Receipt key text exceeds its limit, is not well-formed UTF-16, or contains NUL or a trailing space.",
                paramName
            );
    }
}
