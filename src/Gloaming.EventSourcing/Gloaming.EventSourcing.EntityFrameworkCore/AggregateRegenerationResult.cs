namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>Regeneration outcome after native attempt cleanup. Failures and cancellation are
/// thrown.</summary>
public enum AggregateRegenerationStatus
{
    /// <summary>Commit was acknowledged.</summary>
    Completed = 1,

    /// <summary>The requested stream was not found in the admitted scope; nothing was written.</summary>
    NotFound = 2,

    /// <summary>Recognized competing-writer conflicts exhausted the selected attempt budget;
    /// nothing was written.</summary>
    Conflict = 3,
}

/// <summary>A regeneration outcome after cleanup.</summary>
/// <param name="Status">The outcome.</param>
/// <param name="Attempts">Attempts started, including the last.</param>
/// <param name="CapturedHead">The event head whose repair was committed when the operation ends <see cref="AggregateRegenerationStatus.Completed"/>; otherwise null.</param>
/// <param name="CleanupFailure">What disposing the transaction or scope threw after an acknowledged commit, which it does not undo; otherwise null.</param>
public sealed record AggregateRegenerationResult(
    AggregateRegenerationStatus Status,
    int Attempts,
    AggregateRebuildResult? CapturedHead,
    Exception? CleanupFailure
);
