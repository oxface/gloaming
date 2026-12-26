namespace Gloaming.Messaging;

/// <summary>Counts of one route's outbox work at one moment, as far as the reader can see
/// it.</summary>
/// <param name="ObservedAt">The database time by which every row was counted.</param>
/// <param name="Pending">Undispatched work that is not dead-lettered: the sum of
/// <paramref name="Eligible"/>, <paramref name="Delayed"/> and <paramref name="Leased"/>.</param>
/// <param name="Eligible">Pending work that is available and has no unexpired lease.</param>
/// <param name="Delayed">Pending work without an unexpired lease that is not yet available.</param>
/// <param name="Leased">Pending work with an unexpired lease, available or not.</param>
/// <param name="DeadLetters">Dead-lettered work, whether a failure policy or an envelope that could
/// not be rebuilt stopped it.</param>
/// <param name="OldestEligibleAge">The time since the oldest eligible row was enqueued, or null
/// when none is eligible.</param>
public sealed record OutboxBacklogSnapshot(
    DateTimeOffset ObservedAt,
    long Pending,
    long Eligible,
    long Delayed,
    long Leased,
    long DeadLetters,
    TimeSpan? OldestEligibleAge
);
