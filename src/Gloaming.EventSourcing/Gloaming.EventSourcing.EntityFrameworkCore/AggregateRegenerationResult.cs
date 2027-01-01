namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>The outcome of one regeneration, after its transaction and scope are
/// disposed.</summary>
/// <param name="Status">The outcome.</param>
/// <param name="Attempts">The attempts started, including the last and without the repeats of the
/// context's execution strategy.</param>
/// <param name="CapturedHead">The version and time of the rebuilt stream when the status is
/// <see cref="AggregateRegenerationStatus.Completed"/>; otherwise null.</param>
/// <param name="CleanupFailure">What disposing the transaction or scope, or the context's execution
/// strategy, threw after an acknowledged commit, which it does not undo; otherwise null.</param>
public sealed record AggregateRegenerationResult(
    AggregateRegenerationStatus Status,
    int Attempts,
    AggregateRebuildResult? CapturedHead,
    Exception? CleanupFailure
)
{
    /// <summary>Names the outcome without the cleanup failure's message or stack trace.</summary>
    /// <returns>The status, attempt count, rebuilt stream version and the cleanup failure's type
    /// name.</returns>
    public override string ToString() =>
        $"{nameof(AggregateRegenerationResult)} {{ {nameof(Status)} = {Status}, {nameof(Attempts)} = {Attempts}, {nameof(CapturedHead.Version)} = {CapturedHead?.Version}, {nameof(CleanupFailure)} = {CleanupFailure?.GetType().FullName} }}";
}
