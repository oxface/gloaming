namespace Gloaming.EventSourcing;

/// <summary>The outcome of one generation activation.</summary>
/// <param name="Status">The outcome.</param>
/// <param name="CleanupFailure">For an activation that owns its transaction, what disposing the
/// transaction or scope threw after an acknowledged commit, which it does not undo; otherwise
/// null.</param>
public sealed record ActivationResult(ActivationStatus Status, Exception? CleanupFailure = null);
