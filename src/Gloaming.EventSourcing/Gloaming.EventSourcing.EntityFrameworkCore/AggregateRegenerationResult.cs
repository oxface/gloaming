namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>The outcome of one regeneration, after its transaction and scope are
/// disposed.</summary>
/// <param name="Status">The outcome.</param>
/// <param name="Attempts">The attempts started, including the last.</param>
/// <param name="CapturedHead">The version and time of the rebuilt stream when the status is
/// <see cref="AggregateRegenerationStatus.Completed"/>; otherwise null.</param>
/// <param name="CleanupFailure">What disposing the transaction or scope threw after an acknowledged
/// commit, which it does not undo; otherwise null.</param>
public sealed record AggregateRegenerationResult(
    AggregateRegenerationStatus Status,
    int Attempts,
    AggregateRebuildResult? CapturedHead,
    Exception? CleanupFailure
);
