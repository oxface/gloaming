namespace Gloaming.EventSourcing.EventStoreBehaviour.Storage;

public sealed class CounterClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = DemoData.RecordedAt;
    public int Calls { get; private set; }

    public override DateTimeOffset GetUtcNow()
    {
        Calls++;
        return Now;
    }
}
