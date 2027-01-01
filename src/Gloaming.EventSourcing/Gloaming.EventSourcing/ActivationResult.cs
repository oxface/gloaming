namespace Gloaming.EventSourcing;

/// <summary>The outcome of one generation activation.</summary>
/// <param name="Status">The outcome.</param>
/// <param name="CleanupFailure">For an activation that owns its transaction, what disposing the
/// transaction or scope, or the context's execution strategy, threw after an acknowledged commit,
/// which it does not undo; otherwise null.</param>
public sealed record ActivationResult(ActivationStatus Status, Exception? CleanupFailure = null)
{
    /// <summary>Names the outcome without the cleanup failure's message or stack trace.</summary>
    /// <returns>The status and the cleanup failure's type name.</returns>
    public override string ToString() =>
        $"{nameof(ActivationResult)} {{ {nameof(Status)} = {Status}, {nameof(CleanupFailure)} = {CleanupFailure?.GetType().FullName} }}";
}
