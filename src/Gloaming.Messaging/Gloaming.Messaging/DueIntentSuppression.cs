namespace Gloaming.Messaging;

/// <summary>What <see cref="IDueIntents{TStore}.SuppressAsync"/> found; provisional until the
/// caller commits.</summary>
public enum DueIntentSuppression
{
    /// <summary>The occurrence was pending and is now suppressed.</summary>
    Suppressed = 1,

    /// <summary>The occurrence was already suppressed.</summary>
    AlreadySuppressed = 2,

    /// <summary>The occurrence was already released; its message cannot be recalled.</summary>
    AlreadyReleased = 3,

    /// <summary>No visible occurrence has the key.</summary>
    Missing = 4,
}
