namespace Gloaming.Messaging;

/// <summary>The identity and nominal UTC instant of one occurrence, as an
/// <see cref="IRecurrenceEnvelopeFactory"/> receives them.</summary>
/// <param name="MessageId">Deterministic delivery identity; the factory's <c>OutgoingMessage</c> must use it as its message ID.</param>
/// <param name="OccurrenceId">Deterministic identity of the occurrence within the
/// generation.</param>
/// <param name="DueAt">The occurrence's nominal UTC instant.</param>
public sealed record RecurringOccurrence(Guid MessageId, Guid OccurrenceId, DateTimeOffset DueAt);
