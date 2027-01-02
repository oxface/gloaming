namespace Gloaming.Agents.Behaviour;

// The time that a store records, as the proof chooses it.
public sealed class FixedTime(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}
