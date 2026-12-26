namespace Gloaming.Messaging;

/// <summary>What <see cref="IContributionSets{TStore}.AddAsync"/> did; provisional until the caller
/// commits.</summary>
public enum ContributionResult
{
    /// <summary>The content is stored and the set still needs others.</summary>
    Accepted = 1,

    /// <summary>The contributor already added equal content, whether or not the set has closed;
    /// nothing changed.</summary>
    Duplicate = 2,

    /// <summary>The content is stored, reached the required count and enqueued the completion
    /// notice.</summary>
    Completed = 3,

    /// <summary>The set had already completed; the new content is not stored.</summary>
    AlreadyCompleted = 4,

    /// <summary>The set had already timed out; the new content is not stored.</summary>
    AlreadyTimedOut = 5,
}
