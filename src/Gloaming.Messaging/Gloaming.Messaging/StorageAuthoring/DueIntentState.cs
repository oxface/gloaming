namespace Gloaming.Messaging.StorageAuthoring;

/// <summary>The stored state of a due intent.</summary>
/// <remarks>The numbers are the stored values.</remarks>
public enum DueIntentState
{
    /// <summary>Waiting for release or suppression.</summary>
    Pending = 1,

    /// <summary>Suppressed before it was released.</summary>
    Suppressed = 2,

    /// <summary>Copied into the outbox; it cannot be recalled.</summary>
    Released = 3,
}
