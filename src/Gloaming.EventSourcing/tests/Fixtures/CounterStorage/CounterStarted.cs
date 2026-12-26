namespace Gloaming.EventSourcing.CounterStorage;

internal sealed record CounterStarted(int Value) : CounterEvent;
