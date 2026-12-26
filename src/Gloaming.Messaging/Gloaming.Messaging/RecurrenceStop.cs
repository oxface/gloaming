namespace Gloaming.Messaging;

/// <summary>What one stopping call wrote, provisional until the caller commits.</summary>
/// <remarks>Released occurrences cannot be recalled.</remarks>
/// <param name="Suppressed">The number of pending occurrences that this call suppressed.</param>
/// <param name="MoreWork">Whether pending occurrences remain; repeat until it is false.</param>
public sealed record RecurrenceStop(int Suppressed, bool MoreWork);
