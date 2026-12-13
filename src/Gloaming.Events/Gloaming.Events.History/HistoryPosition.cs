namespace Gloaming.Events.History;

/// <summary>Stream position and recorded timestamp, independent of event payloads.</summary>
/// <param name="StreamVersion">The row's position within its stream.</param>
/// <param name="RecordedAt">The row's recorded time; validation compares instants, so the offset need not be zero.</param>
public readonly record struct HistoryPosition(long StreamVersion, DateTimeOffset RecordedAt);
