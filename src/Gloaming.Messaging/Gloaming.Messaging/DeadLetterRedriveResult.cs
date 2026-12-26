namespace Gloaming.Messaging;

/// <summary>Operator redrive outcome of one dead letter in the caller's transaction.</summary>
public enum DeadLetterRedriveResult
{
    /// <summary>Dead-letter state cleared and eligibility written for the unchanged stored
    /// message.</summary>
    Redriven = 1,

    /// <summary>Nothing changed, because the row is missing or invisible, belongs to another route,
    /// or to another subscription or producer, is completed or not dead-lettered, or has changed
    /// since it was read.</summary>
    NotApplied = 2,
}
