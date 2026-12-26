namespace Gloaming.EventSourcing.EntityFrameworkCore;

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
