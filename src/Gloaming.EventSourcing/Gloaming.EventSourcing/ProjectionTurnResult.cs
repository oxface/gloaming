namespace Gloaming.EventSourcing;

/// <summary>The outcome of one projection turn and the page it read.</summary>
/// <param name="Status">The outcome.</param>
/// <param name="Page">The page the turn read when it ends <see cref="ProjectionTurnStatus.Applied"/> or <see cref="ProjectionTurnStatus.NoWork"/>; otherwise null.</param>
/// <param name="CleanupFailure">For a turn that owns its transaction, what disposing the transaction or scope threw after an acknowledged commit, which it does not undo; otherwise null.</param>
public sealed record ProjectionTurnResult(
    ProjectionTurnStatus Status,
    FeedPage? Page = null,
    Exception? CleanupFailure = null
);
