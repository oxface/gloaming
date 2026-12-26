namespace Gloaming.EventSourcing.CounterStorage;

internal sealed record CounterIncreased(int Amount) : CounterEvent;
