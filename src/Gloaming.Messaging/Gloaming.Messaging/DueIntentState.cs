namespace Gloaming.Messaging;

/// <summary>The stored state of a due intent. The numbers are the stored values.</summary>
public enum DueIntentState
{
    /// <summary>Waiting for release or suppression.</summary>
    Pending = 1,

    /// <summary>Suppressed before it was released.</summary>
    Cancelled = 2,

    /// <summary>Copied into the outbox; it cannot be recalled.</summary>
    Released = 3,
}
