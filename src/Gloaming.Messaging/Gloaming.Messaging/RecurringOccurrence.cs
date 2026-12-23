namespace Gloaming.Messaging;

/// <summary>Identity and nominal UTC instant supplied to a pure consumer envelope factory.</summary>
/// <param name="MessageId">Deterministic delivery identity; the factory's <c>OutgoingMessage</c> must use it as its message ID.</param>
/// <param name="OccurrenceId">Deterministic finite-occurrence identity within the generation.</param>
/// <param name="DueAt">The occurrence's nominal UTC instant.</param>
public sealed record RecurringOccurrence(Guid MessageId, Guid OccurrenceId, DateTimeOffset DueAt);
