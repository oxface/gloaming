namespace Gloaming.EventSourcing;

/// <summary>Captured event-head metadata of reconstructed state. Commit remains caller-owned.</summary>
/// <param name="Version">The captured stream version whose replayed state the repair saved.</param>
/// <param name="RecordedAt">UTC application append time of the last captured event.</param>
public sealed record AggregateRebuildResult(long Version, DateTimeOffset RecordedAt);
