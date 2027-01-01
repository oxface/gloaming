namespace Gloaming.EventSourcing;

/// <summary>The outcome of one projection turn and the page it read.</summary>
/// <param name="Status">The outcome.</param>
/// <param name="Page">The page the turn read when it ends <see cref="ProjectionTurnStatus.Applied"/> or <see cref="ProjectionTurnStatus.NoWork"/>; otherwise null.</param>
/// <param name="CleanupFailure">For a turn that owns its transaction, what disposing the transaction or scope, or the context's execution strategy, threw after an acknowledged commit, which it does not undo; otherwise null.</param>
public sealed record ProjectionTurnResult(
    ProjectionTurnStatus Status,
    FeedPage? Page = null,
    Exception? CleanupFailure = null
)
{
    /// <summary>Names the outcome without the page's events and cursor or the cleanup failure's
    /// message and stack trace.</summary>
    /// <returns>The status, the page's event count and observed head, and the cleanup failure's
    /// type name.</returns>
    public override string ToString() =>
        $"{nameof(ProjectionTurnResult)} {{ {nameof(Status)} = {Status}, EventCount = {Page?.Events.Count}, {nameof(Page.ObservedHead)} = {Page?.ObservedHead}, {nameof(CleanupFailure)} = {CleanupFailure?.GetType().FullName} }}";
}
