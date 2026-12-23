namespace Gloaming.Messaging;

/// <summary>What one stopping call wrote; provisional until the caller commits. Released occurrences cannot be recalled.</summary>
/// <param name="Suppressed">Pending finite occurrences suppressed by this call.</param>
/// <param name="MoreWork">Whether pending occurrences remain; repeat until it is false.</param>
public sealed record RecurrenceStop(int Suppressed, bool MoreWork);
