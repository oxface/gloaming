namespace Gloaming.Messaging;

/// <summary>Operator discard outcome of one dead letter in the caller's transaction.</summary>
public enum DeadLetterDiscardResult
{
    /// <summary>The unchanged dead letter's row deleted.</summary>
    Discarded = 1,

    /// <summary>Nothing changed, because the row is missing or invisible, belongs to another route,
    /// or to another subscription or producer, is completed or not dead-lettered, or has changed
    /// since it was read.</summary>
    NotApplied = 2,
}
