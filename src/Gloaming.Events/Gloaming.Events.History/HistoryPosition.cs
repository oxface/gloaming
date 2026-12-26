namespace Gloaming.Events.History;

/// <summary>One event's version and recorded time, without its payload.</summary>
/// <param name="StreamVersion">The event's version within its stream.</param>
/// <param name="RecordedAt">The event's recorded time, which validation compares as an instant, so
/// its offset need not be zero.</param>
public readonly record struct HistoryPosition(long StreamVersion, DateTimeOffset RecordedAt);
