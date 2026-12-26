namespace Gloaming.EventSourcing.CounterStorage;

public sealed record CounterState(Guid Id, long Version, int Value, DateTimeOffset RecordedAt);
