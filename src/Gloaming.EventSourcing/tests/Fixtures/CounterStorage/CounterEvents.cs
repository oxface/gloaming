namespace Gloaming.EventSourcing.CounterStorage;

internal abstract record CounterEvent;

internal sealed record CounterStarted(int Value) : CounterEvent;

internal sealed record CounterIncreased(int Amount) : CounterEvent;

internal static class CounterEvolution
{
    internal static int Evolve(IEnumerable<CounterEvent> events)
    {
        int? value = null;
        foreach (var @event in events)
            value = @event switch
            {
                CounterStarted started when value is null => started.Value,
                CounterIncreased increased when value is not null => checked(
                    value.Value + increased.Amount
                ),
                _ => throw new InvalidDataException("The counter fact sequence is invalid."),
            };

        return value ?? throw new InvalidDataException("The counter has not started.");
    }
}
