namespace Gloaming.Messaging;

/// <summary>What <see cref="IDueIntents{TStore}.SuppressPendingAsync"/> did; provisional until the
/// caller commits.</summary>
/// <param name="Suppressed">The occurrences this call suppressed.</param>
/// <param name="MoreWork">Whether the schedule still has visible pending occurrences.</param>
public sealed record DueIntentBatchSuppression(int Suppressed, bool MoreWork);
