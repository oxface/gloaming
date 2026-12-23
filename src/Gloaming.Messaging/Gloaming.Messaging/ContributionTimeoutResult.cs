namespace Gloaming.Messaging;

/// <summary>What <see cref="IContributionSets{TStore}.TimeoutAsync"/> did; provisional until the
/// caller commits.</summary>
public enum ContributionTimeoutResult
{
    /// <summary>The set closed and its timeout outcome is enqueued.</summary>
    TimedOut = 1,

    /// <summary>The observation is earlier than the set's due instant; nothing changed.</summary>
    NotDue = 2,

    /// <summary>The set had already completed.</summary>
    AlreadyCompleted = 3,

    /// <summary>The set had already timed out.</summary>
    AlreadyTimedOut = 4,
}
