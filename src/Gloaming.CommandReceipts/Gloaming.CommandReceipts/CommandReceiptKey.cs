namespace Gloaming.CommandReceipts;

/// <summary>
/// Names one logical action that the consumer chose, independently of any delivery or entity.
/// </summary>
public sealed record CommandReceiptKey
{
    private const int MaxScopeKeyLength = 256;
    private const int MaxOperationLength = 128;

    /// <summary>Creates an immutable key from a scope, a command kind and an action's ID.</summary>
    /// <remarks>
    /// The scope records whose action this is; the key neither authenticates the caller nor checks
    /// that the caller may use the scope. Both texts must be well-formed UTF-16 with no NUL and no
    /// trailing space.
    /// </remarks>
    /// <param name="scopeKey">
    /// The namespace of the key, such as a tenant, of at most 256 UTF-16 code units.
    /// </param>
    /// <param name="operation">
    /// The kind of command within that namespace, of at most 128 UTF-16 code units.
    /// </param>
    /// <param name="operationId">The identity of one action.</param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="scopeKey"/> or <paramref name="operation"/> is null.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// A text is empty, too long, ends with a space, contains NUL or is not well-formed UTF-16.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="operationId"/> is empty.
    /// </exception>
    public CommandReceiptKey(string scopeKey, string operation, Guid operationId)
    {
        ValidateText(scopeKey, MaxScopeKeyLength, nameof(scopeKey));
        ValidateText(operation, MaxOperationLength, nameof(operation));
        ArgumentOutOfRangeException.ThrowIfEqual(operationId, Guid.Empty);

        ScopeKey = scopeKey;
        Operation = operation;
        OperationId = operationId;
    }

    /// <summary>The namespace of the key, such as a tenant, as the consumer chose it.</summary>
    /// <remarks>
    /// At most 256 UTF-16 code units of well-formed text, with no NUL and no trailing space.
    /// </remarks>
    public string ScopeKey { get; }

    /// <summary>The stable kind of command within that namespace.</summary>
    /// <remarks>
    /// At most 128 UTF-16 code units of well-formed text, with no NUL and no trailing space.
    /// </remarks>
    public string Operation { get; }

    /// <summary>The stable identity of one action; a retry of the same action reuses it.</summary>
    public Guid OperationId { get; }

    // Every store must keep distinct keys distinct. SQL Server compares nvarchar ignoring
    // trailing spaces; the shared text rule refuses NUL and unpaired surrogates.
    private static void ValidateText(string text, int maxLength, string paramName)
    {
        ArgumentException.ThrowIfNullOrEmpty(text, paramName);

        if (text.Length > maxLength)
            throw new ArgumentException(
                $"Receipt key text must be at most {maxLength} UTF-16 code units.",
                paramName
            );

        if (text[^1] == ' ')
            throw new ArgumentException("Receipt key text must not end with a space.", paramName);

        if (!CommandReceiptRules.IsStorable(text))
            throw new ArgumentException(
                text.Contains('\0', StringComparison.Ordinal)
                    ? "Receipt key text must not contain NUL."
                    : "Receipt key text must be well-formed UTF-16.",
                paramName
            );
    }
}
